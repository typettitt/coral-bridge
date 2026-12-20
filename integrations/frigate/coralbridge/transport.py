"""Reusable HTTP connection with an absolute deadline on every socket operation.

DNS is resolved once at construction using the operating system resolver, before
frame calls begin. Restart the detector after changing an endpoint's DNS address.
No proxy environment variables, redirects or inference retries are used.
"""

import http.client
import io
import math
import socket
import ssl
import threading
import time
from urllib.parse import urlsplit

from .protocol import ContractError, decode_body

BODY_LIMIT = 256 * 1024
HEADER_LIMIT = 16 * 1024
# The service expires idle connections after 30 seconds.
HEALTH_IDLE_LIMIT = 25.0


def _remaining(deadline):
    remaining = deadline - time.monotonic()
    if remaining <= 0:
        raise ContractError("request deadline exceeded", "timeout")
    return remaining


class _DeadlineReader(io.RawIOBase):
    def __init__(self, owner):
        super().__init__()
        self.owner = owner
        owner.readers += 1

    def close(self):
        if not self.closed:
            self.owner.readers -= 1
            if self.owner.close_requested and not self.owner.readers:
                self.owner.socket.close()
        super().close()

    def readable(self):
        return True

    def readinto(self, target):
        owner = self.owner
        owner.check_cancelled()
        owner.socket.settimeout(_remaining(owner.deadline))
        count = owner.socket.recv_into(target)
        owner.received += count
        if owner.received > BODY_LIMIT + HEADER_LIMIT:
            raise ContractError("response wire size limit")
        return count


class _DeadlineSocket:
    def __init__(self, sock, deadline, cancelled):
        self.socket = sock
        self.deadline = deadline
        self.received = 0
        self.readers = 0
        self.close_requested = False
        self.cancelled = cancelled

    def check_cancelled(self):
        if self.cancelled.is_set():
            raise ContractError("request cancelled", "timeout")

    def makefile(self, mode):
        if mode != "rb":
            raise ValueError("read-only socket stream required")
        return io.BufferedReader(_DeadlineReader(self), buffer_size=8192)

    def sendall(self, data):
        self.check_cancelled()
        self.socket.settimeout(_remaining(self.deadline))
        self.socket.sendall(data)

    def close(self):
        self.close_requested = True
        if not self.readers:
            self.socket.close()


class Transport:
    """A single-inflight session; its owner serializes health and detection calls."""

    def __init__(self, endpoint, connect_timeout=0.2):
        try:
            parsed = urlsplit(endpoint)
            port = parsed.port or (443 if parsed.scheme == "https" else 80)
        except (TypeError, ValueError) as error:
            raise ContractError("invalid endpoint", "configuration") from error
        if (
            parsed.scheme not in ("http", "https")
            or not parsed.hostname
            or parsed.username is not None
            or parsed.password is not None
            or parsed.query
            or parsed.fragment
            or parsed.path not in ("", "/")
            or any(ord(c) < 33 or ord(c) == 127 for c in endpoint)
        ):
            raise ContractError("invalid endpoint", "configuration")
        if (
            isinstance(connect_timeout, bool)
            or not isinstance(connect_timeout, (int, float))
            or not math.isfinite(connect_timeout)
            or not 0 < connect_timeout <= 0.2
        ):
            raise ContractError("invalid connect timeout", "configuration")
        self.host = parsed.hostname
        self.port = port
        self.secure = parsed.scheme == "https"
        self.connect_timeout = connect_timeout
        self._context = ssl.create_default_context() if self.secure else None
        try:
            self._addresses = socket.getaddrinfo(
                self.host, self.port, type=socket.SOCK_STREAM
            )
        except OSError as error:
            raise ContractError(
                "endpoint DNS resolution failed", "transport"
            ) from error
        self._connection = None
        self._active_socket = None
        self._cancelled = threading.Event()
        self.generation = 0
        self._last_response = 0.0

    @property
    def connected(self):
        return self._connection is not None and self._connection.sock is not None

    def close(self):
        if self._connection is not None:
            self._connection.close()
            self._connection = None
        self._active_socket = None

    def abort(self):
        """Interrupt the active operation; owner must await it before reuse."""
        self._cancelled.set()
        active = self._active_socket
        if active is not None:
            try:
                active.shutdown(socket.SHUT_RDWR)
            except OSError:
                pass
            active.close()

    def _connect(self, deadline):
        connect_deadline = min(deadline, time.monotonic() + self.connect_timeout)
        last_error = None
        for family, kind, protocol, _, address in self._addresses:
            sock = socket.socket(family, kind, protocol)
            self._active_socket = sock
            try:
                if self._cancelled.is_set():
                    raise ContractError("request cancelled", "timeout")
                sock.settimeout(_remaining(connect_deadline))
                sock.connect(address)
                if self.secure:
                    sock.settimeout(_remaining(connect_deadline))
                    sock = self._context.wrap_socket(sock, server_hostname=self.host)
                    self._active_socket = sock
                if self._cancelled.is_set():
                    raise ContractError("request cancelled", "timeout")
                sock.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
                connection = http.client.HTTPConnection(self.host, self.port)
                connection.sock = _DeadlineSocket(sock, deadline, self._cancelled)
                self._connection = connection
                self.generation += 1
                return
            except (OSError, ContractError) as error:
                sock.close()
                last_error = error
        if isinstance(last_error, ContractError):
            raise last_error
        raise ContractError("connection failed", "transport") from last_error

    def request(self, method, path, deadline, body=None, headers=None):
        """Read one bounded JSON response; never retry an ambiguous failed POST."""
        deadline = min(deadline, time.monotonic() + 1.0)
        self._cancelled.clear()
        probe = method == "GET" and path == "/health" and body is None
        if probe and time.monotonic() - self._last_response >= HEALTH_IDLE_LIMIT:
            self.close()
        reused = self.connected
        try:
            return self._exchange(method, path, deadline, body, headers)
        except ContractError as error:
            # Only a stale reused health socket is safe to retry. Never replay
            # inference or extend the deadline shared with the subsequent POST.
            if not (
                probe
                and reused
                and not self._cancelled.is_set()
                and isinstance(
                    error.__cause__,
                    (
                        http.client.RemoteDisconnected,
                        ConnectionResetError,
                        BrokenPipeError,
                        ConnectionAbortedError,
                    ),
                )
            ):
                raise
            return self._exchange(method, path, deadline, body, headers)

    def _exchange(self, method, path, deadline, body, headers):
        try:
            _remaining(deadline)
            if not self.connected:
                self._connect(deadline)
            connection = self._connection
            connection.sock.deadline = deadline
            connection.sock.received = 0
            connection.request(method, path, body=body, headers=headers or {})
            response = connection.getresponse()
            try:
                if response.status != 200:
                    raise ContractError("unexpected HTTP status", "http")
                header_size = sum(len(k) + len(v) + 4 for k, v in response.getheaders())
                if header_size > HEADER_LIMIT:
                    raise ContractError("response headers limit")
                if response.getheader("Content-Encoding", "identity") != "identity":
                    raise ContractError("encoded response unsupported")
                length = response.getheader("Content-Length")
                if length is not None and response.getheader("Transfer-Encoding"):
                    raise ContractError("ambiguous response framing")
                if length is not None:
                    if not length.isdecimal() or int(length) > BODY_LIMIT:
                        raise ContractError("response size limit")
                chunks = []
                size = 0
                while True:
                    _remaining(deadline)
                    chunk = response.read1(min(8192, BODY_LIMIT + 1 - size))
                    if not chunk:
                        break
                    size += len(chunk)
                    if size > BODY_LIMIT:
                        raise ContractError("response size limit")
                    chunks.append(chunk)
                if length is not None and size != int(length):
                    raise ContractError("truncated response")
                _remaining(deadline)
                result = decode_body(b"".join(chunks))
                _remaining(deadline)
                self._last_response = time.monotonic()
                return result
            finally:
                response.close()
        except ContractError:
            self.close()
            raise
        except TimeoutError as error:
            self.close()
            raise ContractError("request deadline exceeded", "timeout") from error
        except (OSError, http.client.HTTPException, ValueError) as error:
            self.close()
            raise ContractError("HTTP transport failed", "transport") from error
