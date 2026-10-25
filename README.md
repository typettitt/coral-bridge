```
 ██████╗ ██████╗ ██████╗  █████╗ ██╗         ██████╗ ██████╗ ██╗██████╗  ██████╗ ███████╗
██╔════╝██╔═══██╗██╔══██╗██╔══██╗██║         ██╔══██╗██╔══██╗██║██╔══██╗██╔════╝ ██╔════╝
██║     ██║   ██║██████╔╝███████║██║         ██████╔╝██████╔╝██║██║  ██║██║  ███╗█████╗
██║     ██║   ██║██╔══██╗██╔══██║██║         ██╔══██╗██╔══██╗██║██║  ██║██║   ██║██╔══╝
╚██████╗╚██████╔╝██║  ██║██║  ██║███████╗    ██████╔╝██║  ██║██║██████╔╝╚██████╔╝███████╗
 ╚═════╝ ╚═════╝ ╚═╝  ╚═╝╚═╝  ╚═╝╚══════╝    ╚═════╝ ╚═╝  ╚═╝╚═╝╚═════╝  ╚═════╝ ╚══════╝
```

# CoralBridge

Use a Coral M.2 PCIe Edge TPU from Frigate running in Docker on Windows.
CoralBridge runs inference in a native .NET 10 Windows service. A dedicated
Frigate `coralbridge` detector sends bounded HTTP requests and reports detector
failures independently of empty scenes.

```
┌─────────────────────┐     HTTP (port 5555)     ┌──────────────────────┐
│  Frigate (Docker)   │ ──────────────────────▶  │  CoralBridge Service │
│                     │     /v1/vision/detection │  (.NET 10 Windows)   │
└─────────────────────┘                          └──────────┬───────────┘
                                                            │ P/Invoke
                                                            ▼
                                                 ┌──────────────────────┐
                                                 │  Coral M.2 TPU       │
                                                 │  (~24ms inference)   │
                                                 └──────────────────────┘
```

The service retains its DeepStack-compatible `/v1/vision/detection` API for
existing clients. The new Frigate adapter does not depend on Frigate's legacy
DeepStack plugin and never accepts CPU fallback.

## Requirements

- Windows x64, a Coral M.2 PCIe Edge TPU, and its Windows driver/runtime.
- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) to build.
- Docker Desktop using Linux containers for Frigate and adapter image builds.
- `tensorflowlite_c.dll` **2.4.1** and an Edge TPU-compiled model, downloaded
  separately. The tested model is EfficientDet Lite0 320.

See [compatibility](docs/COMPATIBILITY.md) for the retained native runtime and
qualified Frigate revisions. Model/runtime changes require hardware validation.

## Run the Windows service

Clone this repository, then install the included runtime from elevated PowerShell:

```powershell
./runtime/edgetpu_runtime/install.bat
```

Download `tflite-dist.zip` from
[ValYouW/tflite-dist v2.4.1](https://github.com/ValYouW/tflite-dist/releases/tag/v2.4.1).
Extract `libs/windows_x86_64/tensorflowlite_c.dll` from the archive into this
repository's `runtime/` directory. Download the model from Google's Coral test data:

```powershell
New-Item -ItemType Directory -Path models -Force
Invoke-WebRequest `
  -Uri https://raw.githubusercontent.com/google-coral/test_data/master/efficientdet_lite0_320_ptq_edgetpu.tflite `
  -OutFile models/efficientdet_lite0_320_ptq_edgetpu.tflite
dotnet run --project src/CoralBridge.Service -- --CoralBridge:RequireEdgeTpu=true
```

In another terminal, check `Invoke-RestMethod http://localhost:5555/health`.
It must report `status: healthy`, `using_edgetpu: true`, and the expected model
and 320x320 dimensions. For automatic startup, updates, private tests, and
rollback, follow [service operations](docs/frigate/adapter.md).
Build and verify a new package before interrupting a working installation.

## Connect Frigate

Build the pinned stable image with the adapter included:

```powershell
./packaging/frigate/build-images.ps1 -Flavor stable
```

Use the resulting local `coralbridge-frigate:stable` image in your existing
Frigate deployment. Merge the `model` and `detectors` sections from the
[stable example](packaging/frigate/examples/stable.yml); retain your cameras,
storage, networks, and other settings. Its detector entry is:

```yaml
detectors:
  coralbridge:
    type: coralbridge
    endpoint: http://host.docker.internal:5555
    expected_model: efficientdet_lite0_320_ptq_edgetpu.tflite
    service_confidence: null
    threshold: 0.4
    truck_alias: true
    reverse_labels: {car: 2}
    status_path: /tmp/cache/coralbridge/detector.json
```

The explicit `car` mapping resolves duplicate names in the upstream label map.
JPEG encoding, the service's omitted-confidence default of 0.45, and the adapter's
0.4 post-filter preserve migration behavior. Scanning, ordering, and boundary
corrections are described in the [adapter contract](docs/frigate/adapter.md#detection-and-failure-contract).

Pinned development uses `models` and device strings. Use its
[separate example](packaging/frigate/examples/development.yml), not the stable YAML.
See [image builds and validation](docs/frigate/adapter.md#build-and-configure) for immutable
identities and update requirements. A development compatibility test does not
require upgrading a working NVR.

## Monitor

The Windows CLI reports service health and inference statistics:

![CoralBridge CLI](assets/coral-cli-screen-grab.png)

```powershell
dotnet run --project src/CoralBridge.Cli -- health
dotnet run --project src/CoralBridge.Cli -- stats --watch
# Optional: --url http://localhost:5555 or --fahrenheit
```

Check the Frigate detector separately inside its container:

```sh
docker exec frigate python3 -m coralbridge.status /tmp/cache/coralbridge/detector.json
```

The command fails for degraded, missing, stale, or dead-writer state. Frigate's
native result tensor cannot distinguish a failed-frame placeholder from an empty
scene, so its normal health check alone is insufficient for detector monitoring.
Do not automatically restart the whole NVR based on this detector-only check.

## Service configuration and API

Installed-service settings belong under `CoralBridge` in
`appsettings.Production.json`; relative model paths use the executable directory.
Enable strict TPU mode for this adapter:

```json
{
  "CoralBridge": {
    "ModelPath": "models/efficientdet_lite0_320_ptq_edgetpu.tflite",
    "DefaultConfidence": 0.45,
    "BindAddress": "0.0.0.0",
    "Port": 5555,
    "RequireEdgeTpu": true
  }
}
```

`BindAddress` and `Port` select the single listener. The default bind remains all
interfaces for existing deployments; choose an appropriate trusted interface.
The service is intended for a trusted local network and does not add authentication.

| Method | Path | Purpose |
| --- | --- | --- |
| GET | `/` | Service information |
| GET | `/health` | Readiness, TPU/model dimensions, process and model identity |
| GET | `/stats` | Native inference statistics and bounded pipeline metrics |
| POST | `/v1/vision/detection` | Multipart `image`, optional finite `min_confidence` in [0,1] |

Successful responses contain `success: true` and `predictions`, which may be
empty. Existing inference errors retain HTTP 200 with `success: false`; clients
must inspect the envelope. Invalid, oversized, slow, or overloaded requests are
explicitly rejected. Defaults allow four admitted requests, a 250 ms invocation
queue wait, a 10 MiB request, and an 8 MiB image. See
[service operations](docs/frigate/adapter.md) for all limits and error codes.

## Performance

On the tested host, EfficientDet Lite0 320 with the new service and adapter
measured **28.20-28.57 ms end-to-end p95 at 10 requests/s**. All 2,000 staged-service
calls were below 50 ms. Native invocation alone had a diagnostic median near
24 ms; native timing is not whole-request latency.

Simultaneous requests queue for one TPU: a three-client burst test reached
80.82 ms p95. The [performance report](docs/frigate/performance.md) includes
measurement boundaries, confidence intervals, overload accounting, and limitations.

## Build and test

```powershell
dotnet build CoralBridge.slnx -c Release
dotnet test CoralBridge.slnx -c Release --no-build
dotnet format CoralBridge.slnx --verify-no-changes --no-restore
python -m pip install -r integrations/frigate/requirements-test.lock
python -m pytest integrations/frigate/tests
python -m ruff check integrations/frigate packaging/frigate
python -m ruff format --check integrations/frigate packaging/frigate
./packaging/frigate/test-config-matrix.ps1
```

Use Python 3.13 for the isolated local test environment; do not install that lock
over Frigate's own packages. Unit tests use fakes and do not initialize hardware.
Run the .NET, Python, and pinned-image configuration checks locally before
publishing changes. Actual TPU, service-restoration, and private-fixture checks
remain separate hardware gates; unit tests do not replace them.

## License

MIT. Built with [Google Coral](https://coral.ai/), [Frigate](https://frigate.video/),
and the compatible native build from [ValYouW/tflite-dist](https://github.com/ValYouW/tflite-dist).
