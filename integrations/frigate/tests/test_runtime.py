import json
import threading
import time
from contextlib import contextmanager
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

import numpy as np
import pytest

from coralbridge import runtime
from coralbridge.runtime import Adapter
from coralbridge.settings import Settings
from coralbridge.status import StatusStore, read_status


@contextmanager
def peer():
    state = {
        "payload": {"success": True, "predictions": []},
        "posts": 0,
        "gets": 0,
        "delay": 0,
        "health": {
            "status": "healthy",
            "using_edgetpu": True,
            "model": "test.tflite",
            "input_width": 4,
            "input_height": 2,
        },
    }

    class Handler(BaseHTTPRequestHandler):
        protocol_version = "HTTP/1.1"

        def log_message(self, *args):
            pass

        def send_json(self, payload):
            body = json.dumps(payload).encode()
            self.send_response(200)
            self.send_header("Content-Length", str(len(body)))
            self.end_headers()
            try:
                self.wfile.write(body)
            except OSError:
                pass

        def do_GET(self):
            state["gets"] += 1
            self.send_json(state["health"])

        def do_POST(self):
            state["posts"] += 1
            state["last_body"] = self.rfile.read(int(self.headers["Content-Length"]))
            time.sleep(state["delay"])
            self.send_json(state["payload"])

    server = ThreadingHTTPServer(("127.0.0.1", 0), Handler)
    thread = threading.Thread(target=server.serve_forever, daemon=True)
    thread.start()
    try:
        yield f"http://127.0.0.1:{server.server_port}", state
    finally:
        server.shutdown()
        server.server_close()
        thread.join(timeout=1)


@pytest.fixture
def connected(tmp_path):
    with peer() as (endpoint, state):
        settings = Settings(
            endpoint=endpoint,
            expected_model="test.tflite",
            status_path=str(tmp_path / "status.json"),
        )
        adapter = Adapter(settings, {0: "person", 2: "car", 7: "truck"}, 4, 2)
        try:
            yield adapter, state, settings.status_path
        finally:
            adapter.close()


def frame():
    return np.zeros((1, 2, 4, 3), dtype=np.uint8)


def test_ready_then_empty_success_and_idle_heartbeat(connected):
    adapter, state, path = connected
    status = read_status(path)
    assert not status["healthy"] and status["state"]["readiness"] == "ready"
    output = adapter.detect(frame())
    assert output.shape == (20, 6) and output.dtype == np.float32 and not output.any()
    assert read_status(path)["healthy"]
    before = read_status(path)["state"]["heartbeat"]
    time.sleep(0.65)
    assert read_status(path)["state"]["heartbeat"] > before
    assert read_status(path)["healthy"]
    assert adapter.counters["success"] == adapter.counters["empty_success"] == 1
    assert state["posts"] == 1 and b"min_confidence" not in state["last_body"]


@pytest.mark.parametrize(
    "payload",
    [
        {"success": False, "predictions": []},
        {"success": True},
        {"success": True, "predictions": [None]},
        {
            "success": True,
            "predictions": [
                {
                    "label": "person",
                    "confidence": float("nan"),
                    "x_min": 0,
                    "y_min": 0,
                    "x_max": 1,
                    "y_max": 1,
                }
            ],
        },
    ],
)
def test_each_protocol_failure_is_unhealthy_before_fresh_placeholder(
    connected, payload
):
    adapter, state, path = connected
    assert not adapter.detect(frame()).any()
    assert read_status(path)["healthy"]
    state["payload"] = payload
    output = adapter.detect(frame())
    assert not output.any() and not read_status(path)["healthy"]
    assert adapter.counters["success"] == 1 and adapter.counters["failures"] == 1
    output[0, 0] = 99
    assert not adapter.detect(frame()).any()
    assert state["posts"] == 2  # circuit placeholder does not retry failed POST


def test_health_ttl_reconnect_and_identity_fail_closed(connected):
    adapter, state, path = connected
    adapter.detect(frame())
    state["health"].update(instance_id="one", model_id="hash", strict_tpu=True)
    adapter.transport.close()
    # New service response without matching identity is not accepted.
    assert not adapter.detect(frame()).any()
    assert not read_status(path)["healthy"] and state["gets"] == 2
    state["payload"].update(
        instance_id="one", model_id="hash", strict_tpu=True, using_edgetpu=True
    )
    time.sleep(0.27)
    adapter.detect(frame())
    assert read_status(path)["healthy"]
    state["payload"]["instance_id"] = "two"
    adapter.detect(frame())
    assert not read_status(path)["healthy"]


def test_cpu_health_prevents_inference(connected):
    adapter, state, path = connected
    state["health"]["using_edgetpu"] = False
    adapter.transport.close()
    assert not adapter.detect(frame()).any()
    assert state["posts"] == 0 and not read_status(path)["healthy"]


def test_absolute_timeout_discards_late_worker_and_recovers(connected):
    adapter, state, path = connected
    state["delay"] = 1.3
    start = time.monotonic()
    assert not adapter.detect(frame()).any()
    assert time.monotonic() - start < 1.08
    assert not read_status(path)["healthy"] and adapter.counters["success"] == 0
    time.sleep(0.4)
    assert not read_status(path)["healthy"]  # late server/worker cannot heal
    state["delay"] = 0
    restored = time.monotonic()
    for _ in range(5):
        adapter.detect(frame())
        if read_status(path)["healthy"]:
            break
        time.sleep(1)
    assert read_status(path)["healthy"] and time.monotonic() - restored <= 5


def test_encoding_is_inside_deadline_and_worker_does_not_accumulate(
    connected, monkeypatch
):
    adapter, state, path = connected
    original = runtime.Image.fromarray
    release = threading.Event()

    def slow_encode(tensor):
        release.wait(2)
        return original(tensor)

    monkeypatch.setattr(runtime.Image, "fromarray", slow_encode)
    start = time.monotonic()
    assert not adapter.detect(frame()).any()
    assert time.monotonic() - start < 1.08
    worker = adapter._worker
    for _ in range(20):
        assert not adapter.detect(frame()).any()
    assert adapter._worker is worker and adapter._jobs.qsize() == 0
    assert not read_status(path)["healthy"] and state["posts"] == 0
    release.set()
    time.sleep(0.1)
    assert state["posts"] == 0 and not read_status(path)["healthy"]


def test_status_error_prevents_inference_and_is_unhealthy(connected, monkeypatch):
    adapter, state, path = connected
    adapter.detect(frame())

    def fail_write(*args):
        raise OSError("private error text must not leak")

    monkeypatch.setattr(adapter.status, "_write", fail_write)
    assert not adapter.detect(frame()).any()
    assert state["posts"] == 1 and not read_status(path)["healthy"]


def test_slow_status_write_cannot_publish_late_healthy(connected, monkeypatch):
    adapter, state, path = connected
    original = adapter.status._write
    release = threading.Event()

    def delayed(snapshot, revision):
        if snapshot["readiness"] == "healthy":
            release.wait(2)
        original(snapshot, revision)

    monkeypatch.setattr(adapter.status, "_write", delayed)
    start = time.monotonic()
    assert not adapter.detect(frame()).any()
    assert time.monotonic() - start < 1.08
    assert not read_status(path)["healthy"]
    release.set()
    time.sleep(0.1)
    assert not read_status(path)["healthy"] and adapter.counters["success"] == 0


def test_status_missing_bad_stale_and_dead_writer(tmp_path):
    path = tmp_path / "state.json"
    assert not read_status(path)["healthy"]
    path.write_text("garbage")
    assert not read_status(path)["healthy"]
    store = StatusStore(path)
    try:
        assert store.publish({"readiness": "healthy"}, time.monotonic() + 1)
        assert read_status(path)["healthy"]
        assert not read_status(path, now=time.time() + 4)["healthy"]
        assert store.publish({"pid": 999999999}, time.monotonic() + 1)
        assert not read_status(path)["healthy"]
    finally:
        store.close()


def test_dns_startup_is_bounded_and_late_work_cannot_heal(tmp_path, monkeypatch):
    release = threading.Event()
    original = runtime.Transport

    def slow_transport(*args):
        release.wait(2)
        return original(*args)

    monkeypatch.setattr(runtime, "Transport", slow_transport)
    with peer() as (endpoint, state):
        settings = Settings(
            endpoint=endpoint,
            expected_model="test.tflite",
            status_path=str(tmp_path / "status.json"),
        )
        start = time.monotonic()
        adapter = Adapter(settings, {0: "person"}, 4, 2)
        try:
            assert time.monotonic() - start < 1.08
            assert not read_status(settings.status_path)["healthy"]
            release.set()
            time.sleep(0.1)
            assert (
                state["gets"] == 0 and not read_status(settings.status_path)["healthy"]
            )
        finally:
            adapter.close()


def test_probe_backoff_is_capped_and_skipped_frames_do_not_postpone_it(connected):
    adapter, state, path = connected
    state["payload"] = {"success": False}
    for delay in (0.25, 0.5, 1, 2, 2):
        adapter._next_probe = 0
        adapter.detect(frame())
        until = adapter._next_probe
        assert delay - 0.05 <= until - time.monotonic() <= delay
        posts = state["posts"]
        adapter.detect(frame())
        assert adapter._next_probe == until and state["posts"] == posts
        assert not read_status(path)["healthy"]
