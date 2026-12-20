# Contributing to CoralBridge

Include the hardware, runtime and Frigate image revisions relevant to your
change. Use synthetic inputs and redact camera names, network details, logs
and credentials. Keep native binaries, models and camera footage out of Git.

## Build and test

Run these checks from the repository root with the .NET 10 SDK, PowerShell,
Docker Desktop and an activated Python 3.13 virtual environment.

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

See [compatibility](docs/COMPATIBILITY.md) for the validation matrix and
[service operations](docs/frigate/adapter.md) for recovery checks. Include
which tests you ran and any hardware checks that remain unverified. Use the
[security reporting guidance](SECURITY.md) for sensitive findings.
