"""Validated settings shared by Frigate's two configuration entry points."""

import hashlib
import json
import math
import os
import tempfile
from dataclasses import asdict, dataclass, field
from pathlib import Path
from urllib.parse import urlsplit


def _number(value, name, maximum, *, allow_zero=False):
    if isinstance(value, bool) or not isinstance(value, (int, float)):
        raise ValueError(f"{name} must be numeric")
    if not math.isfinite(value) or value > maximum or value < 0:
        raise ValueError(f"{name} outside supported range")
    if not allow_zero and value == 0:
        raise ValueError(f"{name} must be positive")


@dataclass(frozen=True)
class Settings:
    endpoint: str = "http://127.0.0.1:5555"
    expected_model: str = "efficientdet_lite0_320_ptq_edgetpu.tflite"
    service_confidence: float | None = None
    threshold: float = 0.4
    truck_alias: bool = True
    reverse_labels: dict[str, int] = field(default_factory=dict)
    status_path: str | None = None
    detection_timeout: float = 1.0
    connect_timeout: float = 0.2

    def __post_init__(self):
        if not isinstance(self.endpoint, str) or len(self.endpoint) > 2048:
            raise ValueError("endpoint must be a bounded URL")
        try:
            url = urlsplit(self.endpoint)
            port = url.port
        except ValueError as error:
            raise ValueError("invalid endpoint") from error
        if (
            url.scheme not in ("http", "https")
            or not url.hostname
            or url.username is not None
            or url.password is not None
            or url.query
            or url.fragment
            or url.path not in ("", "/")
            or port == 0
            or any(character.isspace() for character in self.endpoint)
            or any(ord(character) < 32 for character in self.endpoint)
        ):
            raise ValueError("endpoint must be an HTTP(S) origin without credentials")
        object.__setattr__(self, "endpoint", self.endpoint.rstrip("/"))
        if (
            not isinstance(self.expected_model, str)
            or not self.expected_model
            or len(self.expected_model) > 256
            or Path(self.expected_model).name != self.expected_model
            or "\\" in self.expected_model
        ):
            raise ValueError("expected_model must be a model filename")
        _number(self.threshold, "threshold", 1, allow_zero=True)
        if self.service_confidence is not None:
            _number(self.service_confidence, "service_confidence", 1, allow_zero=True)
        _number(self.detection_timeout, "detection_timeout", 1)
        _number(self.connect_timeout, "connect_timeout", 0.2)
        if not isinstance(self.truck_alias, bool):
            raise ValueError("truck_alias must be boolean")
        if not isinstance(self.reverse_labels, dict) or len(self.reverse_labels) > 1000:
            raise ValueError("reverse_labels must be a bounded mapping")
        for label, class_id in self.reverse_labels.items():
            if (
                not isinstance(label, str)
                or not label
                or len(label) > 256
                or isinstance(class_id, bool)
                or not isinstance(class_id, int)
                or not 0 <= class_id <= 2**24
            ):
                raise ValueError("reverse_labels requires names and exact float32 IDs")
        if self.status_path is None:
            key = hashlib.sha256(self.endpoint.encode()).hexdigest()[:12]
            cache = Path("/tmp/cache")
            path = (
                cache if cache.is_dir() else Path(tempfile.gettempdir())
            ) / "coralbridge"
            path /= f"status-{os.getpid()}-{key}.json"
            object.__setattr__(self, "status_path", str(path))
        elif (
            not isinstance(self.status_path, str)
            or not self.status_path
            or len(self.status_path) > 4096
            or "\x00" in self.status_path
            or not Path(self.status_path).is_absolute()
        ):
            raise ValueError("status_path must be an absolute local file path")

    @classmethod
    def from_mapping(cls, mapping, environ=None):
        """Apply explicit mapping > CORALBRIDGE_* environment > defaults."""
        environ = os.environ if environ is None else environ
        fields = cls.__dataclass_fields__
        if not isinstance(mapping, dict) or set(mapping) - fields.keys():
            raise ValueError("unknown CoralBridge setting")
        values = {}
        for name in fields:
            if name in mapping:
                values[name] = mapping[name]
                continue
            raw = environ.get(f"CORALBRIDGE_{name.upper()}")
            if raw is None:
                continue
            if name in {
                "service_confidence",
                "threshold",
                "detection_timeout",
                "connect_timeout",
            }:
                if name == "service_confidence" and raw.lower() in {"none", "null"}:
                    values[name] = None
                else:
                    try:
                        values[name] = float(raw)
                    except ValueError as error:
                        raise ValueError(
                            f"invalid {name} environment setting"
                        ) from error
            elif name == "truck_alias":
                if raw.lower() not in {"true", "false"}:
                    raise ValueError("truck_alias environment must be true or false")
                values[name] = raw.lower() == "true"
            elif name == "reverse_labels":
                if len(raw) > 32 * 1024:
                    raise ValueError("reverse_labels environment too large")
                try:
                    values[name] = json.loads(raw)
                except ValueError as error:
                    raise ValueError(
                        "invalid reverse_labels environment JSON"
                    ) from error
            else:
                values[name] = raw
        return cls(**values)

    def as_mapping(self):
        return asdict(self)
