"""Single-flight detector with explicit degraded state and bounded recovery."""

import io
import logging
import queue
import threading
import time

import numpy as np
from PIL import Image

from .protocol import (
    ContractError,
    convert,
    health_valid,
    reverse_labels,
    validate_input,
)
from .status import StatusStore
from .transport import Transport

LOGGER = logging.getLogger(__name__)


class Adapter:
    """Frigate-independent adapter; expected runtime faults never kill its runner."""

    def __init__(self, settings, merged_labels, width, height):
        if (
            isinstance(width, bool)
            or isinstance(height, bool)
            or not isinstance(width, int)
            or not isinstance(height, int)
            or min(width, height) <= 0
            or max(width, height) > 8192
            or width * height > 16_000_000
        ):
            raise ValueError("invalid model dimensions")
        self.settings = settings
        self.width, self.height = width, height
        self.labels = reverse_labels(merged_labels, settings.reverse_labels)
        # Resolver/SSL initialization belongs to the single bounded worker too.
        self.transport = None
        self.status = StatusStore(settings.status_path)
        self._lock = threading.Lock()
        self._jobs = queue.Queue(maxsize=1)
        self._busy = threading.Event()
        self._closed = False
        self._health = None
        self._health_at = -float("inf")
        self._next_probe = 0
        self._probe_failures = 0
        self._last_log = -float("inf")
        self._readiness = "unknown"
        self._fault = None
        self._last_attempt = None
        self._last_success = None
        self._last_health = None
        self.counters = {
            name: 0
            for name in (
                "success",
                "empty_success",
                "failures",
                "unknown",
                "low_score",
                "degenerate",
                "consecutive_failures",
            )
        }
        self._worker = threading.Thread(
            target=self._work, name="coralbridge-http", daemon=True
        )
        self._worker.start()
        deadline = time.monotonic() + settings.detection_timeout
        result = self._submit(None, True, deadline - 0.025)
        if isinstance(result, Exception):
            self._fail(self._category(result), deadline)
        else:
            self._accept_health(result[0])
            self._readiness = "ready"
            self._publish(deadline)

    @staticmethod
    def _category(error):
        category = getattr(error, "category", None)
        if category in {
            "timeout",
            "http",
            "response",
            "connection",
            "transport",
            "protocol",
            "input",
            "health",
            "identity",
        }:
            return category
        if isinstance(error, TimeoutError):
            return "timeout"
        if isinstance(error, ContractError):
            return "protocol"
        return "connection"

    def _publish(self, deadline):
        return self.status.publish(
            {
                "readiness": self._readiness,
                "fault_category": self._fault,
                "last_attempt": self._last_attempt,
                "last_success": self._last_success,
                "last_health_validation": self._last_health,
                "counters": dict(self.counters),
            },
            deadline,
        )

    def _accept_health(self, health):
        self._health = health
        self._health_at = time.monotonic()
        self._last_health = time.time()

    def _fail(self, category, deadline, schedule=True):
        self.counters["failures"] += 1
        self.counters["consecutive_failures"] += 1
        self._readiness, self._fault = "degraded", category
        self._health_at = -float("inf")
        if schedule:
            self._probe_failures += 1
            self._next_probe = time.monotonic() + min(
                2, 0.25 * 2 ** min(3, self._probe_failures - 1)
            )
        now = time.monotonic()
        if now - self._last_log >= 2:
            LOGGER.warning("CoralBridge detector degraded (%s)", category)
            self._last_log = now
        self._publish(deadline)
        return np.zeros((20, 6), dtype=np.float32)

    def detect(self, tensor):
        deadline = time.monotonic() + self.settings.detection_timeout
        if not self._lock.acquire(blocking=False):
            return self._fail("busy", deadline, schedule=False)
        try:
            self._last_attempt = time.time()
            if self._closed:
                return self._fail("stopped", deadline, schedule=False)
            if self._busy.is_set():
                return self._fail("busy", deadline, schedule=False)
            if time.monotonic() < self._next_probe:
                return self._fail("circuit_open", deadline, schedule=False)
            # Persist an in-flight state before work. A late worker never publishes
            # success; only this caller can accept a result before its deadline.
            self._readiness = "checking"
            if not self._publish(deadline - 0.025):
                return self._fail("status_io", deadline, schedule=False)
            required = (
                time.monotonic() - self._health_at >= 1
                or self.transport is None
                or not self.transport.connected
            )
            result = self._submit(tensor, required, deadline - 0.025)
            if isinstance(result, Exception):
                return self._fail(self._category(result), deadline)
            health, output, counts = result
            if required or health is not self._health:
                self._accept_health(health)
            self.counters["success"] += 1
            self.counters["empty_success"] += int(not np.any(output[:, 1]))
            for key, value in counts.items():
                self.counters[key] += value
            self.counters["consecutive_failures"] = 0
            self._last_success = time.time()
            recovered = self._probe_failures > 0
            self._probe_failures, self._next_probe = 0, 0
            self._readiness, self._fault = "healthy", None
            if not self._publish(deadline):
                # Never count a status-unobservable result as successful inference.
                self.counters["success"] -= 1
                self.counters["empty_success"] -= int(not np.any(output[:, 1]))
                return self._fail("status_io", deadline, schedule=False)
            if recovered and time.monotonic() - self._last_log >= 2:
                LOGGER.info("CoralBridge detector recovered")
                self._last_log = time.monotonic()
            return output
        finally:
            self._lock.release()

    def _submit(self, tensor, health_required, deadline):
        if self._busy.is_set() or time.monotonic() >= deadline:
            return TimeoutError("deadline")
        done = threading.Event()
        result = []
        self._busy.set()
        self._jobs.put_nowait((tensor, health_required, deadline, result, done))
        if not done.wait(max(0, deadline - time.monotonic())):
            if self.transport is not None:
                self.transport.abort()
            return TimeoutError("deadline")
        return result[0]

    def _work(self):
        while True:
            job = self._jobs.get()
            if job is None:
                return
            tensor, required, deadline, result, done = job
            try:
                result.append(self._perform(tensor, required, deadline))
            except Exception as error:
                if self.transport is not None:
                    self.transport.close()
                result.append(error)
            finally:
                self._busy.clear()
                done.set()
            if self._closed:
                if self.transport is not None:
                    self.transport.close()
                return

    def _perform(self, tensor, required, deadline):
        if self.transport is None:
            self.transport = Transport(
                self.settings.endpoint, self.settings.connect_timeout
            )
        health = self._health
        if required or not self.transport.connected:
            health = self.transport.request("GET", "/health", deadline)
            if not health_valid(
                health, self.settings.expected_model, self.width, self.height
            ):
                raise ContractError("TPU health mismatch")
            if not self.transport.connected:
                raise ContractError("service must retain the health connection")
        if tensor is None:
            return health, None, None
        validate_input(tensor, self.width, self.height)
        encoded = io.BytesIO()
        Image.fromarray(tensor[0]).save(encoded, format="JPEG")
        boundary = "coralbridge-frame"
        parts = [
            (
                f'--{boundary}\r\nContent-Disposition: form-data; name="image"; '
                'filename="frame.jpg"\r\nContent-Type: image/jpeg\r\n\r\n'
            ).encode(),
            encoded.getvalue(),
            b"\r\n",
        ]
        if self.settings.service_confidence is not None:
            parts.append(
                (
                    f"--{boundary}\r\nContent-Disposition: form-data; "
                    f'name="min_confidence"\r\n\r\n{self.settings.service_confidence}\r\n'
                ).encode()
            )
        parts.append(f"--{boundary}--\r\n".encode())
        payload = self.transport.request(
            "POST",
            "/v1/vision/detection",
            deadline,
            b"".join(parts),
            {"Content-Type": f"multipart/form-data; boundary={boundary}"},
        )
        if "instance_id" in health or "model_id" in health:
            if (
                health.get("strict_tpu") is not True
                or payload.get("using_edgetpu") is not True
                or payload.get("strict_tpu") is not True
                or any(
                    not health.get(key) or payload.get(key) != health[key]
                    for key in ("instance_id", "model_id")
                )
            ):
                raise ContractError("inference identity or TPU policy changed")
        output, counts = convert(
            payload,
            self.width,
            self.height,
            self.labels,
            truck_alias=self.settings.truck_alias,
            cutoff=self.settings.threshold,
        )
        if time.monotonic() >= deadline:
            raise TimeoutError("deadline")
        return health, output, counts

    def close(self):
        self._closed = True
        self.status.close()
        if not self._busy.is_set():
            if self.transport is not None:
                self.transport.close()
            self._jobs.put_nowait(None)
        self._worker.join(timeout=0.1)
