"""Socket-level deadline and framing tests with disposable loopback peers."""

import contextlib
import http.server
import json
import socket
import threading
import time

import pytest

from coralbridge.protocol import ContractError
from coralbridge.transport import BODY_LIMIT, Transport

EMPTY = b'{"success":true,"predictions":[]}'


@contextlib.contextmanager
def peer(action):
    class Handler(http.server.BaseHTTPRequestHandler):
        protocol_version = "HTTP/1.1"

        def do_GET(self):
            self.server.calls.append((self.command, self.path, self.client_address))
            try:
                action(self)
            except (OSError, ValueError):
                self.close_connection = True

        def do_POST(self):
            self.rfile.read(int(self.headers.get("Content-Length", 0)))
            self.do_GET()

        def log_message(self, *_):
            pass

    server = http.server.ThreadingHTTPServer(("127.0.0.1", 0), Handler)
    server.daemon_threads = True
    server.calls = []
    thread = threading.Thread(target=server.serve_forever, daemon=True)
    thread.start()
    try:
        yield f"http://127.0.0.1:{server.server_port}", server.calls
    finally:
        server.shutdown()
        server.server_close()
        thread.join(timeout=1)


def reply(handler, body=EMPTY, status=200):
    handler.send_response(status)
    handler.send_header("Content-Length", str(len(body)))
    handler.end_headers()
    handler.wfile.write(body)


def test_reuse_connection_no_dns_per_frame_and_no_environment_proxy(monkeypatch):
    monkeypatch.setenv("HTTP_PROXY", "http://127.0.0.1:1")
    monkeypatch.setenv("HTTPS_PROXY", "http://127.0.0.1:1")
    monkeypatch.setenv("NO_PROXY", "")
    with peer(reply) as (url, calls):
        transport = Transport(url)
        monkeypatch.setattr(socket, "getaddrinfo", lambda *_a, **_k: pytest.fail("DNS"))
        try:
            assert not transport.connected
            for _ in range(3):
                result = transport.request(
                    "POST", "/detect", time.monotonic() + 1, b"x"
                )
                assert result == {"success": True, "predictions": []}
            assert transport.connected and transport.generation == 1
            assert len(calls) == 3 and len({row[2] for row in calls}) == 1
        finally:
            transport.close()
        assert not transport.connected


@pytest.mark.parametrize("where", ["headers", "body", "chunked"])
def test_absolute_deadline_stops_continuously_trickling_peer(where):
    def trickle(handler):
        if where == "headers":
            payload = b"HTTP/1.1 200 OK\r\nX-Slow: " + b"a" * 30
        elif where == "body":
            handler.send_response(200)
            handler.send_header("Content-Length", str(len(EMPTY)))
            handler.end_headers()
            payload = EMPTY
        else:
            handler.send_response(200)
            handler.send_header("Transfer-Encoding", "chunked")
            handler.end_headers()
            payload = b"1\r\n{\r\n" * 30
        for byte in payload:
            handler.connection.sendall(bytes([byte]))
            time.sleep(0.025)

    with peer(trickle) as (url, calls):
        transport = Transport(url)
        started = time.monotonic()
        with pytest.raises(ContractError) as caught:
            transport.request("POST", "/detect", started + 0.2, b"x")
        assert caught.value.category == "timeout"
        assert time.monotonic() - started < 0.45
        assert len(calls) == 1 and not transport.connected


def test_deadline_includes_time_already_spent_before_request():
    with peer(reply) as (url, calls):
        transport = Transport(url)
        with pytest.raises(ContractError, match="deadline"):
            transport.request("POST", "/detect", time.monotonic() - 0.01, b"x")
        assert calls == []


def test_health_and_inference_share_one_absolute_budget():
    def delayed(handler):
        time.sleep(0.12)
        reply(handler)

    with peer(delayed) as (url, calls):
        transport = Transport(url)
        start = time.monotonic()
        deadline = start + 0.2
        assert transport.request("GET", "/health", deadline)
        with pytest.raises(ContractError) as caught:
            transport.request("POST", "/detect", deadline, b"x")
        assert caught.value.category == "timeout"
        assert time.monotonic() - start < 0.4
        assert len(calls) == 2


def test_abort_interrupts_blocked_read_and_session_can_recover():
    received = threading.Event()

    def waiting(handler):
        if handler.path == "/slow":
            received.set()
            time.sleep(0.8)
        reply(handler)

    with peer(waiting) as (url, _):
        transport = Transport(url)
        failures = []

        def request():
            try:
                transport.request("GET", "/slow", time.monotonic() + 1)
            except ContractError as error:
                failures.append(error)

        worker = threading.Thread(target=request)
        worker.start()
        assert received.wait(0.5)
        start = time.monotonic()
        transport.abort()
        worker.join(timeout=0.3)
        assert not worker.is_alive() and failures
        assert time.monotonic() - start < 0.35
        try:
            assert transport.request("GET", "/health", time.monotonic() + 1)
            assert transport.generation == 2
        finally:
            transport.close()


@pytest.mark.parametrize("status", [301, 302, 307, 400, 500, 503])
def test_http_failure_never_redirects_or_retries(status):
    with peer(lambda h: reply(h, status=status)) as (url, calls):
        transport = Transport(url)
        with pytest.raises(ContractError) as caught:
            transport.request("POST", "/detect", time.monotonic() + 1, b"x")
        assert caught.value.category == "http"
        assert len(calls) == 1 and not transport.connected


def test_mid_response_disconnect_is_not_retried():
    def disconnect(handler):
        handler.send_response(200)
        handler.send_header("Content-Length", "100")
        handler.end_headers()
        handler.wfile.write(b"{")
        handler.close_connection = True

    with peer(disconnect) as (url, calls):
        transport = Transport(url)
        with pytest.raises(ContractError):
            transport.request("POST", "/detect", time.monotonic() + 1, b"x")
        assert len(calls) == 1 and not transport.connected


@pytest.mark.parametrize("framing", ["length", "chunked", "close"])
def test_body_size_bound_for_all_supported_framing(framing):
    def oversized(handler):
        handler.send_response(200)
        if framing == "length":
            handler.send_header("Content-Length", str(BODY_LIMIT + 1))
        elif framing == "chunked":
            handler.send_header("Transfer-Encoding", "chunked")
        else:
            handler.send_header("Connection", "close")
            handler.close_connection = True
        handler.end_headers()
        if framing == "chunked":
            handler.wfile.write(f"{BODY_LIMIT + 1:x}\r\n".encode())
        handler.wfile.write(b" " * (BODY_LIMIT + 1))
        if framing == "chunked":
            handler.wfile.write(b"\r\n0\r\n\r\n")

    with peer(oversized) as (url, _):
        transport = Transport(url)
        with pytest.raises(ContractError, match="limit"):
            transport.request("GET", "/health", time.monotonic() + 1)
        assert not transport.connected


def test_exact_limit_chunked_body_and_keepalive():
    body = EMPTY + b" " * (BODY_LIMIT - len(EMPTY))

    def chunked(handler):
        handler.send_response(200)
        handler.send_header("Transfer-Encoding", "chunked")
        handler.end_headers()
        handler.wfile.write(f"{len(body):x}\r\n".encode() + body + b"\r\n0\r\n\r\n")

    with peer(chunked) as (url, _):
        transport = Transport(url)
        try:
            assert transport.request("GET", "/health", time.monotonic() + 1)
            assert transport.connected
        finally:
            transport.close()


@pytest.mark.parametrize("body", [b"{", b"\xff", b"[" * 2000, b""])
def test_invalid_json_is_explicit_failure(body):
    with peer(lambda h: reply(h, body=body)) as (url, _):
        transport = Transport(url)
        with pytest.raises(ContractError, match="JSON"):
            transport.request("GET", "/health", time.monotonic() + 1)


def test_header_limit_and_unsupported_compression():
    for key, value in [("X-Large", "x" * 17000), ("Content-Encoding", "gzip")]:

        def headers(handler, key=key, value=value):
            handler.send_response(200)
            handler.send_header(key, value)
            handler.send_header("Content-Length", str(len(EMPTY)))
            handler.end_headers()
            handler.wfile.write(EMPTY)

        with peer(headers) as (url, _):
            transport = Transport(url)
            with pytest.raises(ContractError):
                transport.request("GET", "/health", time.monotonic() + 1)


def test_success_false_is_decoded_for_runtime_to_reject():
    with peer(lambda h: reply(h, body=b'{"success":false}')) as (url, _):
        transport = Transport(url)
        try:
            assert transport.request("POST", "/detect", time.monotonic() + 1) == {
                "success": False
            }
        finally:
            transport.close()


@pytest.mark.parametrize(
    "endpoint",
    [
        "ftp://host",
        "http://user:secret@host",
        "http://host/path",
        "http://host?q=1",
        "http://host#fragment",
        "http://host:99999",
        "http://host\n",
        "not-a-url",
    ],
)
def test_invalid_endpoint_is_static_configuration_error(endpoint):
    with pytest.raises(ContractError) as caught:
        Transport(endpoint)
    assert caught.value.category == "configuration"


@pytest.mark.parametrize("timeout", [0, -1, 0.21, float("nan"), True])
def test_connect_budget_is_bounded(timeout):
    with pytest.raises(ContractError):
        Transport("http://127.0.0.1", timeout)


def test_prediction_count_limit_is_enforced_before_returning_json():
    body = json.dumps({"success": True, "predictions": [{}] * 1001}).encode()
    with peer(lambda h: reply(h, body=body)) as (url, _):
        transport = Transport(url)
        try:
            with pytest.raises(ContractError):
                transport.request("POST", "/detect", time.monotonic() + 1)
        finally:
            transport.close()


def test_idle_probe_reconnects_before_service_timeout():
    with peer(reply) as (url, calls):
        transport = Transport(url)
        try:
            transport.request("GET", "/health", time.monotonic() + 1)
            transport._last_response -= 26
            transport.request("GET", "/health", time.monotonic() + 1)
            transport.request("POST", "/detect", time.monotonic() + 1, b"x")
            assert transport.generation == 2
            assert calls[0][2] != calls[1][2] == calls[2][2]
        finally:
            transport.close()


@pytest.mark.parametrize("method", ["GET", "POST"])
def test_only_reused_health_get_retries_disconnect_once(method):
    def disconnect(handler):
        if len(handler.server.calls) == 1:
            reply(handler)
        else:
            handler.close_connection = True

    with peer(disconnect) as (url, calls):
        transport = Transport(url)
        transport.request("GET", "/health", time.monotonic() + 1)
        with pytest.raises(ContractError):
            transport.request(
                method,
                "/health" if method == "GET" else "/detect",
                time.monotonic() + 1,
            )
        assert len(calls) == (3 if method == "GET" else 2)
        assert not transport.connected


def test_early_health_disconnect_recovers_on_fresh_socket():
    def drop_second(handler):
        if len(handler.server.calls) == 2:
            handler.close_connection = True
        else:
            reply(handler)

    with peer(drop_second) as (url, calls):
        transport = Transport(url)
        try:
            transport.request("GET", "/health", time.monotonic() + 1)
            assert transport.request("GET", "/health", time.monotonic() + 1)
            assert len(calls) == 3 and transport.generation == 2
        finally:
            transport.close()
