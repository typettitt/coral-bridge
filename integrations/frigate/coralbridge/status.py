"""Bounded atomic detector status and an independent local monitoring command."""

import argparse
import json
import os
import threading
import time
import uuid
from pathlib import Path

MAX_STATUS_BYTES = 8192


def writer_alive(pid):
    if isinstance(pid, bool) or not isinstance(pid, int) or pid <= 0:
        return False
    if os.name == "nt":
        import ctypes

        kernel = ctypes.windll.kernel32
        kernel.OpenProcess.restype = ctypes.c_void_p
        handle = kernel.OpenProcess(0x1000, False, pid)
        if not handle:
            return False
        try:
            code = ctypes.c_ulong()
            return (
                bool(
                    kernel.GetExitCodeProcess(
                        ctypes.c_void_p(handle), ctypes.byref(code)
                    )
                )
                and code.value == 259
            )
        finally:
            kernel.CloseHandle(ctypes.c_void_p(handle))
    try:
        os.kill(pid, 0)
        return True
    except (ProcessLookupError, PermissionError):
        return False


def read_status(path, now=None):
    """Return a small sanitized result; invalid/dead/stale writers fail closed."""
    now = time.time() if now is None else now
    try:
        with Path(path).open("rb") as source:
            body = source.read(MAX_STATUS_BYTES + 1)
        if len(body) > MAX_STATUS_BYTES:
            raise ValueError("oversized")
        state = json.loads(body)
        valid = (
            state.get("schema_version") == 1
            and isinstance(state.get("instance_id"), str)
            and isinstance(state.get("heartbeat"), (int, float))
            and 0 <= now - state["heartbeat"] <= 3
            and writer_alive(state.get("pid"))
        )
        healthy = valid and state.get("readiness") == "healthy"
        return {"healthy": bool(healthy), "state": state if valid else None}
    except (OSError, ValueError, TypeError, AttributeError):
        return {"healthy": False, "state": None}


def monitor_status(path):
    """Observe completion within one second, including continuously busy writers."""
    deadline = time.monotonic() + 1.0
    baseline = None
    while True:
        status = read_status(path)
        state = status["state"]
        if status["healthy"] or state is None or state.get("readiness") != "checking":
            return status
        if state.get("fault_category") is not None:
            return status
        counters = state.get("counters", {})
        if isinstance(counters, dict) and all(
            type(counters.get(key)) is int and counters[key] >= 0
            for key in ("success", "failures", "consecutive_failures")
        ):
            if counters["consecutive_failures"]:
                return status
            current = (
                state["instance_id"],
                state["pid"],
                counters["failures"],
                counters["success"],
            )
            if baseline is None:
                baseline = current
            elif current[:3] != baseline[:3] or current[3] < baseline[3]:
                return status
            elif current[3] > baseline[3]:
                return {"healthy": True, "state": state, "observed_progress": True}
        remaining = deadline - time.monotonic()
        if remaining <= 0:
            return status
        time.sleep(min(0.05, remaining))


class StatusStore:
    """One writer, one replaceable snapshot; no growing queue or per-frame thread.

    Frame callers wait only to their deadline. The daemon owns file I/O, including
    the independent heartbeat, so a slow local filesystem cannot stall inference
    callers or create accumulating workers. Use the local writable runtime cache.
    """

    def __init__(self, path):
        self.path = Path(path)
        self.path.parent.mkdir(parents=True, exist_ok=True)
        self._condition = threading.Condition()
        self._revision = 0
        self._written = -1
        self._failed = False
        self._stopped = False
        self._state = {
            "schema_version": 1,
            "instance_id": uuid.uuid4().hex,
            "pid": os.getpid(),
            "heartbeat": 0,
            "last_attempt": None,
            "last_success": None,
            "last_health_validation": None,
            "readiness": "unknown",
            "fault_category": None,
            "counters": {},
        }
        self._thread = threading.Thread(
            target=self._run, name="coralbridge-status", daemon=True
        )
        self._thread.start()

    def publish(self, changes, deadline):
        with self._condition:
            self._state.update(changes)
            self._revision += 1
            revision = self._revision
            self._condition.notify_all()
            while self._written < revision and not self._failed:
                remaining = deadline - time.monotonic()
                if remaining <= 0:
                    return False
                self._condition.wait(remaining)
            return not self._failed

    def _write(self, state, revision):
        body = json.dumps(state, allow_nan=False, separators=(",", ":")).encode()
        if len(body) > MAX_STATUS_BYTES:
            raise ValueError("status exceeds bound")
        temporary = self.path.with_name(self.path.name + ".tmp")
        descriptor = os.open(temporary, os.O_WRONLY | os.O_CREAT | os.O_TRUNC, 0o600)
        try:
            with os.fdopen(descriptor, "wb") as target:
                target.write(body)
            with self._condition:
                if revision == self._revision:
                    os.replace(temporary, self.path)
        finally:
            temporary.unlink(missing_ok=True)

    def _run(self):
        last_written = -1
        while True:
            with self._condition:
                if self._stopped:
                    return
                if self._revision == last_written:
                    self._condition.wait(0.5)
                    if self._stopped:
                        return
                revision = self._revision
                snapshot = dict(self._state)
                snapshot["heartbeat"] = time.time()
            try:
                self._write(snapshot, revision)
            except (OSError, ValueError):
                # Do not leave the last healthy result after a normal I/O error.
                try:
                    self.path.unlink(missing_ok=True)
                except OSError:
                    pass
                with self._condition:
                    self._failed = True
                    self._condition.notify_all()
                return
            with self._condition:
                self._written = revision
                last_written = revision
                self._condition.notify_all()

    def close(self):
        self.publish(
            {"readiness": "stopped", "fault_category": "stopped"},
            time.monotonic() + 0.1,
        )
        with self._condition:
            self._stopped = True
            self._condition.notify_all()
        self._thread.join(timeout=0.1)


def main(argv=None):
    parser = argparse.ArgumentParser(
        description="Check CoralBridge detector status without restarting Frigate"
    )
    parser.add_argument("path", type=Path)
    args = parser.parse_args(argv)
    status = monitor_status(args.path)
    print(json.dumps(status, allow_nan=False))
    return 0 if status["healthy"] else 1


if __name__ == "__main__":
    raise SystemExit(main())
