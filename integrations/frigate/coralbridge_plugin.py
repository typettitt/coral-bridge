"""Frigate registration shim; copy into frigate/detectors/plugins/coralbridge.py."""

from typing import ClassVar, Literal

from coralbridge.runtime import Adapter
from frigate.detectors.detection_api import DetectionApi
from frigate.detectors.detector_config import BaseDetectorConfig, ModelTypeEnum
from pydantic import ConfigDict, Field, model_validator

from coralbridge.settings import Settings


class CoralBridgeConfig(BaseDetectorConfig):
    type: Literal["coralbridge"] = "coralbridge"
    endpoint: str = "http://127.0.0.1:5555"
    expected_model: str = "efficientdet_lite0_320_ptq_edgetpu.tflite"
    service_confidence: float | None = None
    threshold: float = 0.4
    truck_alias: bool = True
    reverse_labels: dict[str, int] = Field(default_factory=dict)
    status_path: str | None = None
    detection_timeout: float = 1.0
    connect_timeout: float = 0.2
    device_spec_field: ClassVar[str] = "endpoint"
    device_spec_type: ClassVar[type] = str
    shareable: ClassVar[bool] = False
    model_config = ConfigDict(extra="forbid", protected_namespaces=())

    @model_validator(mode="before")
    @classmethod
    def resolve_settings(cls, values):
        if not isinstance(values, dict):
            return values
        settings = Settings.from_mapping(
            {
                key: value
                for key, value in values.items()
                if key in Settings.__dataclass_fields__
            }
        )
        return {**values, **settings.as_mapping()}


class CoralBridge(DetectionApi):
    type_key = "coralbridge"
    supported_models = [ModelTypeEnum.ssd]

    def __init__(self, detector_config):
        super().__init__(detector_config)
        model = detector_config.model
        if (
            model.input_tensor.value != "nhwc"
            or model.input_pixel_format.value != "rgb"
            or model.input_dtype.value != "int"
        ):
            raise ValueError("CoralBridge requires RGB uint8 NHWC model input")
        settings = Settings.from_mapping(
            {
                name: getattr(detector_config, name)
                for name in Settings.__dataclass_fields__
            },
            environ={},
        )
        self.adapter = Adapter(settings, model.merged_labelmap, self.width, self.height)

    def detect_raw(self, tensor_input):
        return self.adapter.detect(tensor_input)

    def close(self):
        self.adapter.close()
