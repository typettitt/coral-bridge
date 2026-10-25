import json
import os
import time

import pytest

from coralbridge import status


def write_state(path, **changes):
    state = {
        "schema_version": 1,
        "instance_id": "test-detector",
        "heartbeat": time.time(),
        "pid": os.getpid(),
        "readiness": "checking",
    }
    state.update(changes)
    path.write_text(json.dumps(state), encoding="utf-8")


@pytest.fixture
def clock(monkeypatch):
    elapsed = [0.0]
    monkeypatch.setattr(status.time, "monotonic", lambda: elapsed[0])

    def sleep(seconds):
        elapsed[0] += seconds

    monkeypatch.setattr(status.time, "sleep", sleep)
    return elapsed


def test_cli_waits_for_live_checking_frame_then_reports_healthy(
    tmp_path, clock, monkeypatch, capsys
):
    path = tmp_path / "status.json"
    write_state(path)

    def complete_frame(seconds):
        clock[0] += seconds
        if clock[0] >= 0.15:
            write_state(path, readiness="healthy")

    monkeypatch.setattr(status.time, "sleep", complete_frame)
    assert status.main([str(path)]) == 0
    assert json.loads(capsys.readouterr().out)["healthy"]
    assert 0 < clock[0] <= 1


def test_cli_fails_persistent_checking_within_one_second(tmp_path, clock, capsys):
    path = tmp_path / "status.json"
    write_state(path)
    assert status.main([str(path)]) == 1
    result = json.loads(capsys.readouterr().out)
    assert not result["healthy"] and result["state"]["readiness"] == "checking"
    assert clock[0] == pytest.approx(1.0)


@pytest.mark.parametrize(
    "changes",
    [
        {"readiness": "degraded"},
        {"readiness": "ready"},
        {"heartbeat": 0},
        {"pid": 999999999},
        {"schema_version": 2},
    ],
)
def test_monitor_never_waits_for_fault_stale_or_dead_writer(tmp_path, clock, changes):
    path = tmp_path / "status.json"
    write_state(path, **changes)
    assert not status.monitor_status(path)["healthy"]
    assert clock[0] == 0


def test_monitor_missing_or_malformed_status_fails_immediately(tmp_path, clock):
    path = tmp_path / "status.json"
    assert not status.monitor_status(path)["healthy"]
    path.write_text("not json", encoding="utf-8")
    assert not status.monitor_status(path)["healthy"]
    assert clock[0] == 0


def test_monitor_stops_waiting_when_checking_turns_degraded(
    tmp_path, clock, monkeypatch
):
    path = tmp_path / "status.json"
    write_state(path)

    def fail_frame(seconds):
        clock[0] += seconds
        write_state(path, readiness="degraded")

    monkeypatch.setattr(status.time, "sleep", fail_frame)
    result = status.monitor_status(path)
    assert not result["healthy"] and result["state"]["readiness"] == "degraded"
    assert 0 < clock[0] < 1


def test_monitor_accepts_observed_success_during_continuous_checking(
    tmp_path, clock, monkeypatch
):
    path = tmp_path / "status.json"
    counters = {"success": 10, "failures": 0, "consecutive_failures": 0}
    write_state(path, counters=counters)

    def complete_busy_frame(seconds):
        clock[0] += seconds
        write_state(path, counters=counters | {"success": 11})

    monkeypatch.setattr(status.time, "sleep", complete_busy_frame)
    result = status.monitor_status(path)
    assert result["healthy"] and result["observed_progress"]
    assert result["state"]["readiness"] == "checking"
    assert 0 < clock[0] < 1


@pytest.mark.parametrize(
    "changes",
    [
        {},
        {"counters": {"success": 11, "failures": 1, "consecutive_failures": 0}},
        {"instance_id": "replacement"},
        {"fault_category": "connection"},
        {"counters": {"success": True, "failures": 0, "consecutive_failures": 0}},
    ],
)
def test_monitor_requires_same_writer_fault_free_progress(
    tmp_path, clock, monkeypatch, changes
):
    path = tmp_path / "status.json"
    baseline = {"success": 10, "failures": 0, "consecutive_failures": 0}
    write_state(path, counters=baseline)

    def update_checking(seconds):
        clock[0] += seconds
        write_state(path, **({"counters": baseline} | changes))

    monkeypatch.setattr(status.time, "sleep", update_checking)
    assert not status.monitor_status(path)["healthy"]
    assert 0 < clock[0] <= 1
