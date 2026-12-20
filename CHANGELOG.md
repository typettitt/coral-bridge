# Changelog

## v1.1.0

Source release. See [security notes](SECURITY.md) before deployment.

- Added a Windows tray dashboard with a simulated preview and optional sign-in startup.
- Updated the terminal monitor to show live inference trends alongside device statistics.
- Added a dedicated Frigate detector with separate failure reporting and recovery checks.
- Pinned the stable Frigate image to 0.18.3. See [compatibility](docs/COMPATIBILITY.md) for the revisions tested on hardware.
- Added strict TPU readiness checks, request limits and pipeline timing metrics.
- Documented service installation, detector monitoring and rollback.
