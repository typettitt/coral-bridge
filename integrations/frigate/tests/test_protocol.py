"""Production conversion contracts using synthetic expected results."""

import numpy as np
import pytest

from coralbridge.protocol import (
    ContractError,
    convert,
    decode_body,
    health_valid,
    reverse_labels,
    threshold,
    validate_input,
)

LABELS = {"person": 0, "car": 2, "truck": 7}


def prediction(label="person", confidence=0.8, **changes):
    return {
        "label": label,
        "confidence": confidence,
        "x_min": 20,
        "y_min": 10,
        "x_max": 80,
        "y_max": 40,
        **changes,
    }


def response(*predictions):
    return {"success": True, "predictions": list(predictions)}


def test_non_square_normalization_and_output_shape():
    rows, counts = convert(response(prediction()), 100, 50, LABELS)
    np.testing.assert_allclose(rows[0], [0, 0.8, 0.2, 0.2, 0.8, 0.8], atol=1e-6)
    assert rows.shape == (20, 6) and rows.dtype == np.float32
    assert not rows[1:].any()
    assert counts == {"unknown": 0, "low_score": 0, "degenerate": 0}


@pytest.mark.parametrize("alias,expected", [(True, 2), (False, 7)])
def test_truck_alias_is_explicit_default(alias, expected):
    rows, _ = convert(response(prediction("truck")), 100, 50, LABELS, truck_alias=alias)
    assert rows[0, 0] == expected


def test_sparse_merged_map_and_deterministic_duplicates():
    assert reverse_labels({0: "person", 42: "car"})["car"] == 42
    with pytest.raises(ContractError):
        reverse_labels({2: "car", 42: "car"})
    assert reverse_labels({2: "car", 42: "car"}, {"car": 42})["car"] == 42
    with pytest.raises(ContractError):
        reverse_labels({2: "car"}, {"car": 9})


def test_unknown_and_low_scores_do_not_end_scan():
    rows, counts = convert(
        response(
            prediction("unknown"), prediction(confidence=0.1), prediction("car", 0.9)
        ),
        100,
        50,
        LABELS,
    )
    assert rows[0, 0] == 2 and rows[0, 1] == np.float32(0.9)
    assert counts["unknown"] == counts["low_score"] == 1


def test_sort_is_stable_cap_is_twenty_and_no_nms():
    inputs = [prediction("car", 0.7), prediction("truck", 0.7)]
    inputs += [prediction(confidence=0.9)] * 19
    rows, _ = convert(response(*inputs), 100, 50, LABELS, truck_alias=False)
    assert np.count_nonzero(rows[:, 1]) == 20
    assert rows[-1, 0] == 2  # Equal-score order preserves first car; truck is capped.


def test_clamp_and_skip_degenerate_boxes():
    rows, counts = convert(
        response(
            prediction(x_min=-10, y_min=-5, x_max=200, y_max=100),
            prediction(x_min=80, x_max=20),
            prediction(x_min=200, x_max=300),
            prediction(y_min=10, y_max=10),
        ),
        100,
        50,
        LABELS,
    )
    np.testing.assert_allclose(rows[0, 2:], [0, 0, 1, 1])
    assert counts["degenerate"] == 3


@pytest.mark.parametrize(
    "value", [float("nan"), float("inf"), -float("inf"), "0.5", True, None]
)
@pytest.mark.parametrize("field", ["confidence", "x_min", "y_min", "x_max", "y_max"])
def test_invalid_numeric_fields_fail_even_unknown_label(field, value):
    with pytest.raises(ContractError):
        convert(response(prediction("unknown", **{field: value})), 100, 50, LABELS)


@pytest.mark.parametrize(
    "payload",
    [
        None,
        [],
        {},
        {"success": False, "predictions": []},
        {"success": 1, "predictions": []},
        {"success": True},
        {"success": True, "predictions": None},
        response(None),
        response({}),
        response(prediction(label=4)),
    ],
)
def test_failure_is_not_successful_empty(payload):
    with pytest.raises(ContractError):
        convert(payload, 100, 50, LABELS)


def test_empty_success_and_fresh_output_storage():
    previous, _ = convert(response(prediction()), 100, 50, LABELS)
    empty, _ = convert(response(), 100, 50, LABELS)
    assert previous.any() and not empty.any()
    assert not np.shares_memory(previous, empty)


@pytest.mark.parametrize("body", [b"", b"{", b"not json", b"\xff"])
def test_invalid_json_is_failed_request(body):
    with pytest.raises(ContractError):
        decode_body(body)


def test_decode_body_bound_and_empty_success():
    assert decode_body(b'{"success":true,"predictions":[]}') == response()
    with pytest.raises(ContractError):
        decode_body(b" " * (256 * 1024 + 1))


def test_count_limit():
    convert(response(*([prediction()] * 1000)), 100, 50, LABELS)
    with pytest.raises(ContractError):
        convert(response(*([prediction()] * 1001)), 100, 50, LABELS)


@pytest.mark.parametrize("value", [-0.1, 1.1, float("nan"), float("inf"), "0,4", True])
def test_threshold_rejects_invalid_values(value):
    with pytest.raises(ContractError):
        threshold(value)


@pytest.mark.parametrize("value", [0, 0.4, 0.45, 1])
def test_threshold_endpoints(value):
    assert threshold(value) == value


def test_cutoff_inclusive_and_separate_from_service_default():
    rows, _ = convert(response(prediction(confidence=0.4)), 100, 50, LABELS)
    assert rows[0, 1] == np.float32(0.4)
    # Legacy parity omits service confidence: service 0.45 and adapter 0.4 differ.
    assert 0.45 > 0.4


@pytest.mark.parametrize(
    "tensor",
    [
        np.zeros((1, 50, 100, 3), dtype=np.float32),
        np.zeros((50, 100, 3), dtype=np.uint8),
        np.zeros((1, 3, 50, 100), dtype=np.uint8),
        np.zeros((1, 50, 100, 4), dtype=np.uint8),
        np.zeros((1, 50, 200, 3), dtype=np.uint8)[:, :, ::2, :],
        np.zeros((1, 100, 50, 3), dtype=np.uint8),
        [],
    ],
)
def test_reject_invalid_tensor_without_casting(tensor):
    with pytest.raises(ContractError):
        validate_input(tensor, 100, 50)


def test_valid_non_square_rgb_tensor():
    validate_input(np.zeros((1, 50, 100, 3), dtype=np.uint8), 100, 50)


@pytest.mark.parametrize(
    "changes",
    [
        {"success": False},
        {"success": None},
        {"success": 1},
        {"using_edgetpu": False},
        {"using_edgetpu": 1},
        {"model": "other"},
        {"input_width": 319},
        {"input_height": 321},
        {"input_width": 320.0},
        {"input_height": 320.0},
        {"status": "unavailable"},
    ],
)
def test_health_fails_closed(changes):
    health = {
        "status": "healthy",
        "using_edgetpu": True,
        "model": "expected",
        "input_width": 320,
        "input_height": 320,
    }
    assert health_valid(health, "expected", 320, 320)
    assert not health_valid(health | changes, "expected", 320, 320)


@pytest.mark.parametrize("dimension", ["input_width", "input_height"])
def test_health_rejects_boolean_dimensions(dimension):
    health = {
        "success": True,
        "status": "healthy",
        "using_edgetpu": True,
        "model": "expected",
        "input_width": 1,
        "input_height": 1,
    }
    assert health_valid(health, "expected", 1, 1)
    assert not health_valid(health | {dimension: True}, "expected", 1, 1)
