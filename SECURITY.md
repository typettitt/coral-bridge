# Security

## Network settings

CoralBridge accepts camera frames over plain HTTP. The service has no built-in
authentication. By default it listens on `0.0.0.0:5555`. Restrict inbound access
to the Frigate network and trusted monitoring clients. Keep the port off the
public internet and avoid exposing it to guest networks.

For host-only tests, use `--CoralBridge:BindAddress=127.0.0.1`. For Docker,
verify that the selected interface is reachable from the container. See the
[service settings](docs/frigate/adapter.md#windows-service-settings) for
request limits, queueing and strict TPU mode.

## Image decoding

NuGet reports moderate and high severity advisories for the pinned ImageSharp
3.1.12 dependency. Treat incoming images as trusted inputs only. Review the
advisories with `dotnet list package --vulnerable --include-transitive` before
deployment. Network restrictions do not patch the dependency.

## Reporting a vulnerability

Use the repository's private vulnerability reporting option if available.
Otherwise, request a private contact from a maintainer before sending details.
Include the affected version, the impact and a minimal reproduction with
synthetic data. Keep camera frames, credentials, network addresses, full NVR
configuration and sensitive logs out of public issues.
