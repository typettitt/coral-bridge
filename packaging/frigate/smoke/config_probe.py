"""Exercise real Frigate configuration, runner factory and adapter over HTTP."""

import copy
import hashlib
import importlib.metadata
import json
import multiprocessing as mp
import os
import sys
import threading
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

import numpy as np
import yaml
from pydantic import ValidationError

from coralbridge.status import read_status
from frigate.config import FrigateConfig
from frigate.detectors.detector_types import api_types
from frigate.object_detection.base import DetectorRunner, LocalObjectDetector
from frigate.version import VERSION

MODEL = "efficientdet_lite0_320_ptq_edgetpu.tflite"
IDENTITY = {
    "using_edgetpu": True,
    "strict_tpu": True,
    "instance_id": "config-probe",
    "model_id": "a" * 64,
}


class Service(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def log_message(self, *_args):
        pass

    def respond(self, payload):
        body = json.dumps(payload).encode()
        self.send_response(200)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def do_GET(self):
        assert self.path == "/health"
        self.respond(
            {
                "status": "healthy",
                "model": MODEL,
                "input_width": 320,
                "input_height": 320,
                **IDENTITY,
            }
        )

    def do_POST(self):
        assert self.path == "/v1/vision/detection"
        length = int(self.headers["Content-Length"])
        assert 0 < length < 1024 * 1024
        body = self.rfile.read(length)
        assert b"image/jpeg" in body
        self.respond(
            {
                "success": True,
                "predictions": [
                    {
                        "label": "person",
                        "confidence": 0.9,
                        "x_min": 64,
                        "y_min": 32,
                        "x_max": 256,
                        "y_max": 224,
                    }
                ],
                **IDENTITY,
            }
        )


def main():
    flavor = sys.argv[1]
    server = ThreadingHTTPServer(("127.0.0.1", 0), Service)
    thread = threading.Thread(target=server.serve_forever, daemon=True)
    thread.start()
    endpoint = f"http://127.0.0.1:{server.server_port}"
    # The inherited upstream labelmap maps both IDs 2 and 7 to car.
    os.environ["CORALBRIDGE_REVERSE_LABELS"] = '{"car":2}'
    os.environ["CORALBRIDGE_ENDPOINT"] = "http://127.0.0.1:1"
    os.environ["CORALBRIDGE_STATUS_PATH"] = "/tmp/cache/coralbridge-probe.json"
    os.environ["CORALBRIDGE_THRESHOLD"] = "0.4" if flavor == "development" else "0.95"
    model = {
        "width": 320,
        "height": 320,
        "input_tensor": "nhwc",
        "input_pixel_format": "rgb",
        "input_dtype": "int",
        "labelmap": {0: "human", 90: "person"},
    }
    raw = {"mqtt": {"enabled": False}, "cameras": {}}
    if flavor == "development":
        raw["models"] = [{**model, "devices": [f"coralbridge:{endpoint}"]}]
    else:
        raw["model"] = model
        raw["detectors"] = {
            "probe": {"type": "coralbridge", "endpoint": endpoint, "threshold": 0.4}
        }
    config = FrigateConfig(**raw)
    assert "coralbridge" in api_types
    if flavor == "development":
        from frigate.detectors.device import build_detector_config

        resolved_model = config.models[0]
        device = config.devices_for_model(resolved_model)[0]
        assert not device.shareable
        detector_config = build_detector_config(device, resolved_model)
        duplicate = copy.deepcopy(raw)
        duplicate["models"][0]["devices"] *= 2
        try:
            FrigateConfig(**duplicate)
        except (ValidationError, ValueError) as error:
            assert "only run one detection process" in str(error)
        else:
            raise AssertionError("duplicate non-shareable endpoint accepted")
    else:
        detector_config = config.detectors["probe"]
        unknown = copy.deepcopy(raw)
        unknown["detectors"]["probe"]["unknown_option"] = 1
        try:
            FrigateConfig(**unknown)
        except (ValidationError, ValueError):
            pass
        else:
            raise AssertionError("unknown plugin option accepted")
    assert detector_config.endpoint == endpoint
    assert detector_config.threshold == 0.4
    assert detector_config.reverse_labels == {"car": 2}
    assert detector_config.model.width == 320
    queue = mp.Queue()
    runner = DetectorRunner(
        "coralbridge_probe",
        queue,
        [],
        mp.Value("d", 0),
        mp.Value("d", 0),
        config,
        detector_config,
        mp.Event(),
    )
    assert runner.detector_config.type == "coralbridge"
    local = LocalObjectDetector(detector_config)
    try:
        output = local.detect_raw(np.zeros((1, 320, 320, 3), dtype=np.uint8))
        assert output.shape == (20, 6) and output.dtype == np.float32
        np.testing.assert_allclose(output[0], [90, 0.9, 0.1, 0.2, 0.7, 0.8])
        assert np.count_nonzero(output[1:]) == 0
        assert Path(detector_config.status_path).is_file()
        assert read_status(detector_config.status_path)["healthy"]
    finally:
        local.detect_api.close()
        queue.close()
        server.shutdown()
        server.server_close()
        thread.join(timeout=2)
    deepstack_present = Path("frigate/detectors/plugins/deepstack.py").exists()
    if flavor != "stable":
        assert not deepstack_present
        assert "frigate.detectors.plugins.deepstack" not in sys.modules
    source_hashes = {
        path: hashlib.sha256(Path(path).read_bytes()).hexdigest()
        for path in [
            "frigate/config/config.py",
            "frigate/detectors/detector_types.py",
            "frigate/object_detection/base.py",
            "frigate/watchdog.py",
        ]
    }
    adapter_files = {
        relative: hashlib.sha256(Path(relative).read_bytes()).hexdigest()
        for relative in [
            "coralbridge/__init__.py",
            "coralbridge/settings.py",
            "coralbridge/protocol.py",
            "coralbridge/transport.py",
            "coralbridge/runtime.py",
            "coralbridge/status.py",
        ]
    }
    adapter_files["coralbridge_plugin.py"] = hashlib.sha256(
        Path("frigate/detectors/plugins/coralbridge.py").read_bytes()
    ).hexdigest()
    if len(sys.argv) > 2:
        example = FrigateConfig(**yaml.safe_load(Path(sys.argv[2]).read_text()))
        if flavor == "development":
            example_model = example.models[0]
            example_device = example.devices_for_model(example_model)[0]
            example_detector = build_detector_config(example_device, example_model)
            assert not example_device.shareable
        else:
            example_detector = example.detectors["coralbridge"]
        assert example_detector.endpoint == "http://host.docker.internal:5555"
        assert example_detector.threshold == 0.4
        assert example_detector.reverse_labels == {"car": 2}
        assert example_detector.model.width == example_detector.model.height == 320
    print(
        json.dumps(
            {
                "flavor": flavor,
                "version": VERSION,
                "status": "PASS",
                "python": sys.version.split()[0],
                "packages": {
                    name: importlib.metadata.version(name)
                    for name in ["numpy", "Pillow", "requests", "pydantic"]
                },
                "deepstack_present": deepstack_present,
                "source_hashes": source_hashes,
                "adapter_files": adapter_files,
                "public_example_validated": len(sys.argv) > 2,
                "scope": "real config + runner constructor + product adapter HTTP invocation",
            }
        )
    )


if __name__ == "__main__":
    main()
