# Changelog

## v1.2.0

- Added experimental support for the exact 320 × 320 [YOLOv9s Slim v2.2 Edge TPU model](docs/frigate/coral-benchmarks.md#trying-slim-safely). EfficientDet Lite0 remains the default. Download weights separately.
- Renewed idle connections before the Windows service closes them. A dropped health check can reconnect once within its deadline. Detection requests are never replayed.
- Pinned the stable Frigate image to [0.18.4](https://github.com/blakeblackshear/frigate/releases/tag/v0.18.4). Rebuild the adapter image to pick up both the upstream security update and connection fix.
- Published [PCIe Coral latency and person detection results](docs/frigate/coral-benchmarks.md), including the evaluation method and limitations.

Existing Lite0 installations can keep their model and settings. See [update and rollback instructions](docs/frigate/adapter.md#install-update-and-roll-back).

## v1.1.0

Source release. See [security notes](SECURITY.md) before deployment.

- Added a Windows tray dashboard with a simulated preview and optional sign-in startup.
- Updated the terminal monitor to show live inference trends alongside device statistics.
- Added a dedicated Frigate detector with separate failure reporting and recovery checks.
- Pinned the stable Frigate image to 0.18.3. See [compatibility](docs/COMPATIBILITY.md) for the revisions tested on hardware.
- Added strict TPU readiness checks, request limits and pipeline timing metrics.
- Documented service installation, detector monitoring and rollback.
