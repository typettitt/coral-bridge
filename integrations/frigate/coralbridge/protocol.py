"""Validated CoralBridge response and tensor conversion."""

import json
import math

import numpy as np


class ContractError(ValueError):
    """A static invalid setting or a failed frame; never successful empty output."""

    def __init__(self, message, category="protocol"):
        super().__init__(message)
        self.category = category


def decode_body(body):
    if len(body) > 256 * 1024:
        raise ContractError("response size limit")
    objects = 0

    def bounded_object(pairs):
        nonlocal objects
        objects += 1
        if objects > 1001:
            raise ContractError("response object count limit")
        return pairs

    try:
        result = json.loads(body, object_hook=bounded_object)
    except (ValueError, UnicodeError, RecursionError) as error:
        raise ContractError("invalid JSON") from error
    if isinstance(result, dict) and isinstance(result.get("predictions"), list):
        if len(result["predictions"]) > 1000:
            raise ContractError("prediction count limit")
    return result


def finite_number(value):
    if isinstance(value, bool) or not isinstance(value, (int, float)):
        raise ContractError("numeric type")
    try:
        finite = math.isfinite(value)
    except OverflowError:
        finite = False
    if not finite:
        raise ContractError("nonfinite number")
    return value


def threshold(value):
    value = finite_number(value)
    if not 0 <= value <= 1:
        raise ContractError("confidence range")
    return value


def validate_input(tensor, width, height):
    if not isinstance(tensor, np.ndarray):
        raise ContractError("array required")
    if tensor.dtype != np.uint8 or tensor.shape != (1, height, width, 3):
        raise ContractError("RGB uint8 NHWC model shape required")
    if not tensor.flags.c_contiguous:
        raise ContractError("contiguous tensor required")


def reverse_labels(merged_map, explicit=None):
    explicit = explicit or {}
    result = {}
    for class_id, label in merged_map.items():
        if (
            isinstance(class_id, bool)
            or not isinstance(class_id, int)
            or not 0 <= class_id <= 2**24
            or not isinstance(label, str)
            or not label
        ):
            raise ContractError("invalid label map", "configuration")
        if label in result and label not in explicit:
            raise ContractError("ambiguous reverse label")
        result[label] = class_id
    for label, class_id in explicit.items():
        if merged_map.get(class_id) != label:
            raise ContractError("invalid explicit reverse label")
        result[label] = class_id
    return result


def convert(payload, width, height, labels, *, truck_alias=True, cutoff=0.4):
    """Convert a bounded response into fresh Frigate rows and correction counts."""
    threshold(cutoff)
    if (
        not isinstance(payload, dict)
        or payload.get("success") is not True
        or not isinstance(payload.get("predictions"), list)
    ):
        raise ContractError("failed response")
    if len(payload["predictions"]) > 1000:
        raise ContractError("prediction count limit")
    if width <= 0 or height <= 0:
        raise ContractError("invalid dimensions")
    output = np.zeros((20, 6), dtype=np.float32)
    rows = []
    counters = {"unknown": 0, "low_score": 0, "degenerate": 0}
    for prediction in payload["predictions"]:
        if not isinstance(prediction, dict):
            raise ContractError("malformed prediction")
        if not isinstance(prediction.get("label"), str):
            raise ContractError("invalid label")
        try:
            score, x1, y1, x2, y2 = (
                finite_number(prediction[name])
                for name in ("confidence", "x_min", "y_min", "x_max", "y_max")
            )
        except KeyError as error:
            raise ContractError("missing field") from error
        if abs(score) > np.finfo(np.float32).max:
            raise ContractError("score outside output range")
        label = prediction["label"]
        if truck_alias and label == "truck":
            label = "car"
        if label not in labels:
            counters["unknown"] += 1
            continue
        if score < cutoff:
            counters["low_score"] += 1
            continue
        x1, x2 = (min(width, max(0, value)) for value in (x1, x2))
        y1, y2 = (min(height, max(0, value)) for value in (y1, y2))
        if x2 <= x1 or y2 <= y1:
            counters["degenerate"] += 1
            continue
        rows.append(
            [labels[label], score, y1 / height, x1 / width, y2 / height, x2 / width]
        )
    rows.sort(key=lambda row: -row[1])
    for index, row in enumerate(rows[:20]):
        output[index] = row
    return output, counters


def health_valid(health, model, width, height):
    return (
        isinstance(health, dict)
        and health.get("success", True) is True
        and health.get("status") == "healthy"
        and health.get("using_edgetpu") is True
        and health.get("model") == model
        and type(health.get("input_width")) is int
        and type(health.get("input_height")) is int
        and health.get("input_width") == width
        and health.get("input_height") == height
    )
