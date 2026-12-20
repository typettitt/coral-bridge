<p align="center">
  <img src="assets/coral.png" width="104" height="104" alt="CoralBridge icon" />
</p>

<h1 align="center">CoralBridge</h1>

<p align="center">
  <strong>Use your Windows Coral Edge TPU with Frigate in Docker.</strong><br />
  Frigate sends frames to a local Windows service that runs object detection on your M.2 accelerator.
</p>

<div align="center">

[![Windows x64](https://img.shields.io/badge/Windows-x64-1674C8?style=for-the-badge)](#set-up-the-service)
[![.NET 10](https://img.shields.io/badge/.NET-10-5835A8?style=for-the-badge&logo=dotnet&logoColor=white)](CONTRIBUTING.md)
[![Frigate in Docker](https://img.shields.io/badge/Docker-Frigate-125F83?style=for-the-badge&logo=docker&logoColor=white)](#connect-frigate)
[![Coral Edge TPU](https://img.shields.io/badge/Coral-Edge_TPU-AE4038?style=for-the-badge)](docs/COMPATIBILITY.md)
[![MIT license](https://img.shields.io/badge/License-MIT-385751?style=for-the-badge)](LICENSE)

[Desktop app](#monitor) · [Setup](#set-up-the-service) · [Frigate](#connect-frigate) · [Benchmarks](#performance) · [API](docs/frigate/adapter.md#service-configuration-and-api)

</div>

[![CoralBridge Desktop on Windows displaying simulated Edge TPU telemetry](assets/desktop-showcase.png)](assets/desktop-showcase.png)

*Desktop preview with simulated data. Select the image for full resolution or [view the dashboard alone](assets/desktop.png).*

## How it works

Frigate keeps control of your cameras and recordings. Its `coralbridge` detector sends JPEG frames to the Windows host and returns object labels, scores and bounding boxes to Frigate. The adapter requires TPU inference and tracks detector failures separately from empty scenes.

```mermaid
flowchart LR
    F["Frigate · Docker"] <-->|JPEG / predictions| S["CoralBridge · Windows service"]
    S <-->|PCIe| T["Coral M.2 Edge TPU"]
    M["Desktop app or CLI"] -.->|Health and stats| S
    style S fill:#ff806e,color:#111827,stroke:#ba483c
```

## Monitor

**Already running CoralBridge?** Open either monitor without restarting your service. Both read telemetry independently of Frigate. You can close them while detection continues.

From PowerShell at the repository root with the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) installed, try the Windows dashboard with simulated data.

```powershell
dotnet run --project src/CoralBridge.Desktop -- --demo
```

Omit `-- --demo` to connect to the local service. See the [desktop guide](docs/DESKTOP.md) to publish the app and start it in the tray at sign-in. The [Windows service](docs/frigate/adapter.md#install-update-and-roll-back) can start at boot before anyone signs in.

### Terminal dashboard

Watch throughput, inference latency and TPU temperature from a terminal or an SSH session.

[![CoralBridge terminal dashboard showing simulated inference activity, latency and TPU temperature](assets/terminal-showcase.png)](assets/terminal-showcase.png)

*Simulated telemetry in the CLI. [View the terminal alone](assets/coral-cli-screen-grab.png) or [watch the dashboard update](assets/monitor.gif).*

```powershell
dotnet run --project src/CoralBridge.Cli -- health
dotnet run --project src/CoralBridge.Cli -- stats --watch
```

Press **Space** to pause or resume and **Ctrl+C** to exit. Use `--fahrenheit` for °F, `--url` to select another service, or omit `--watch` for a single reading.

## Set up the service

For a new installation, use Windows x64 with a Coral M.2 PCIe Edge TPU, the .NET 10 SDK and Docker Desktop running Linux containers. If your NVR is already in use, follow the [update and rollback procedure](docs/frigate/adapter.md#install-update-and-roll-back) before changing anything.

1. Follow [Coral’s Windows instructions](https://coral.ai/docs/m2/get-started/) to install the PCIe driver and runtime. Extract the runtime into `runtime/edgetpu_runtime/` so the build can find `libedgetpu/direct/x64_windows/edgetpu.dll` beneath it.
2. Extract `libs/windows_x86_64/tensorflowlite_c.dll` from [tflite-dist.zip v2.4.1](https://github.com/ValYouW/tflite-dist/releases/tag/v2.4.1) into `runtime/`. Check the [tested combinations](docs/COMPATIBILITY.md) before substituting a different library or model.
3. Download the TPU-compiled EfficientDet Lite0 model and start the service from the repository root.

> [!IMPORTANT]
> The default listener accepts unauthenticated HTTP on all interfaces at port 5555. Restrict access to the trusted host and Frigate network before starting it. See [network settings](SECURITY.md).

```powershell
New-Item -ItemType Directory -Path models -Force
$model = Join-Path $PWD 'models/efficientdet_lite0_320_ptq_edgetpu.tflite'
Invoke-WebRequest -Uri https://raw.githubusercontent.com/google-coral/test_data/master/efficientdet_lite0_320_ptq_edgetpu.tflite -OutFile $model
dotnet run --project src/CoralBridge.Service -- --CoralBridge:RequireEdgeTpu=true "--CoralBridge:ModelPath=$model"
```

In another terminal, run `Invoke-RestMethod http://localhost:5555/health`. Look for `healthy`, `using_edgetpu` set to `true` and the expected 320 × 320 model. Stop this foreground test before [installing the automatic service](docs/frigate/adapter.md#install-update-and-roll-back).

## Connect Frigate

Build the [pinned stable image](packaging/frigate/base-images.lock.json) with the adapter included.

```powershell
./packaging/frigate/build-images.ps1 -Flavor stable
```

Use `coralbridge-frigate:stable` in your deployment. Merge **both** `model` and `detectors` from the [stable example](packaging/frigate/examples/stable.yml). Keep your existing cameras, storage and network settings. The example reaches Windows at `http://host.docker.internal:5555` and resolves duplicate `car` labels with `reverse_labels: {car: 2}`.

Check the detector separately from the container. A healthy Frigate process can still have a stalled detector.

```sh
docker exec frigate python3 -m coralbridge.status /tmp/cache/coralbridge/detector.json
```

See [detector monitoring](docs/frigate/adapter.md#monitor-the-detector) for status meanings and recovery. For the pinned development build, use the [development example](packaging/frigate/examples/development.yml).

## Performance

In the October 2026 benchmark at **10 requests per second**, end-to-end p95 latency measured **28.20–28.57 ms** on the tested host with EfficientDet Lite0 320. All 2,000 staged-service calls finished within 50 ms. Three simultaneous clients sharing one TPU reached 80.82 ms p95.

**Coral model comparison** · [See the results and recommended settings](docs/frigate/coral-benchmarks.md). In a Windows loopback trial, experimental YOLOv9s Slim reduced median detector time from 27.51 ms to 9.73 ms. Lite0 remains the default. [Try Slim on a test system](docs/frigate/coral-benchmarks.md#trying-slim-safely).

The [benchmark report](docs/frigate/performance.md) explains the test setup and why native inference time differs from end-to-end latency.

## Project

[Build and test](CONTRIBUTING.md) · [Compatibility](docs/COMPATIBILITY.md) · [Changelog](CHANGELOG.md) · [Security](SECURITY.md) · [MIT license](LICENSE)

Built with [Google Coral](https://coral.ai/), [Frigate](https://frigate.video/) and [ValYouW/tflite-dist](https://github.com/ValYouW/tflite-dist). Third-party drivers, libraries and models retain their own licenses.
