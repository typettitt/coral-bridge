"""Settings are validated before a detector or network connection is created."""

import os
from pathlib import Path

import pytest

from coralbridge.settings import Settings


def test_defaults_are_visible_and_bounded():
    settings = Settings.from_mapping({}, {})
    assert settings.service_confidence is None
    assert settings.threshold == 0.4
    assert settings.truck_alias
    assert settings.detection_timeout == 1
    assert settings.connect_timeout == 0.2
    assert Path(settings.status_path).is_absolute()
    assert str(os.getpid()) in settings.status_path


def test_explicit_settings_win_over_environment_even_false_zero_and_none():
    settings = Settings.from_mapping(
        {"truck_alias": False, "threshold": 0, "service_confidence": None},
        {
            "CORALBRIDGE_TRUCK_ALIAS": "true",
            "CORALBRIDGE_THRESHOLD": "0.9",
            "CORALBRIDGE_SERVICE_CONFIDENCE": "0.7",
            "CORALBRIDGE_ENDPOINT": "http://localhost:1234/",
        },
    )
    assert not settings.truck_alias
    assert settings.threshold == 0
    assert settings.service_confidence is None
    assert settings.endpoint == "http://localhost:1234"


def test_environment_values_and_default_status_are_endpoint_specific():
    first = Settings.from_mapping(
        {},
        {
            "CORALBRIDGE_TRUCK_ALIAS": "false",
            "CORALBRIDGE_SERVICE_CONFIDENCE": "0.3",
            "CORALBRIDGE_REVERSE_LABELS": '{"car": 2}',
        },
    )
    assert not first.truck_alias
    assert first.service_confidence == 0.3
    assert first.reverse_labels == {"car": 2}
    assert first.status_path != Settings(endpoint="http://localhost:1234").status_path


@pytest.mark.parametrize(
    "endpoint",
    [
        "ftp://localhost",
        "http://user:password@localhost",
        "http://localhost/path",
        "http://localhost?token=secret",
        "http://localhost#fragment",
        "http://",
        "http://localhost:99999",
        "http://localhost:0",
        "http://local host",
        "http://localhost\n",
        "http://localhost:abc",
        23,
        "http://[bad]",
    ],
)
def test_endpoint_rejects_unsafe_or_ambiguous_origins(endpoint):
    with pytest.raises(ValueError):
        Settings(endpoint=endpoint)


@pytest.mark.parametrize(
    "mapping",
    [
        {"threshold": True},
        {"threshold": "0.5"},
        {"threshold": float("nan")},
        {"threshold": -0.1},
        {"threshold": 1.1},
        {"service_confidence": float("inf")},
        {"detection_timeout": 1.01},
        {"detection_timeout": 0},
        {"connect_timeout": 0.21},
        {"truck_alias": "false"},
        {"reverse_labels": {"car": True}},
        {"reverse_labels": {"car": 2**24 + 1}},
        {"reverse_labels": []},
        {"expected_model": "../model"},
        {"expected_model": "x\\model"},
        {"status_path": "relative.json"},
        {"unknown": 1},
    ],
)
def test_invalid_values_fail_before_runtime(mapping):
    with pytest.raises(ValueError):
        Settings.from_mapping(mapping, {})


@pytest.mark.parametrize(
    "environ",
    [
        {"CORALBRIDGE_THRESHOLD": "NaN"},
        {"CORALBRIDGE_THRESHOLD": "invalid"},
        {"CORALBRIDGE_TRUCK_ALIAS": "yes"},
        {"CORALBRIDGE_REVERSE_LABELS": "not json"},
        {"CORALBRIDGE_REVERSE_LABELS": "[]"},
    ],
)
def test_invalid_environment_fails(environ):
    with pytest.raises(ValueError):
        Settings.from_mapping({}, environ)


def test_ipv6_and_https_and_explicit_status_path(tmp_path):
    settings = Settings.from_mapping(
        {
            "endpoint": "https://[::1]:5555/",
            "status_path": str(tmp_path / "detector.json"),
        },
        {},
    )
    assert settings.endpoint == "https://[::1]:5555"
    assert settings.as_mapping()["status_path"] == str(tmp_path / "detector.json")
