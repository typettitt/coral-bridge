# Frigate adapter and service operations

The `coralbridge` detector bridges a complete Frigate container to the Windows
CoralBridge service. It uses the existing TPU model/runtime over JPEG/HTTP and
does not depend on Frigate's DeepStack plugin. Supported revisions and native
binaries are listed in [compatibility](../COMPATIBILITY.md).

## Build and configure

```powershell
./packaging/frigate/build-images.ps1 -Flavor stable
./packaging/frigate/test-config-matrix.ps1
```

The builder locks full upstream images by digest in
[`base-images.lock.json`](../../packaging/frigate/base-images.lock.json), copies
only seven named production Python files, and installs no packages. It preserves
upstream startup and health checks. Labels record upstream revision, adapter
source hash, and Dockerfile hash. Use `-OutputPath <path>` for a build manifest.
The local tags are `coralbridge-frigate:stable`, `stable-no-deepstack` (a test
variant), and `development`. Nothing is published or started by the builder.

Retain the resulting immutable image identity for deployment and rollback. Inputs
are pinned and replayable; BuildKit timestamps/attestations can change output
metadata, so independently rebuilt images are not promised byte-identical digests.
The configuration matrix checks real upstream config builders, runner creation,
source hashes, example YAML, product HTTP output, and detector status.

Merge the appropriate example into your existing configuration:

- [Stable 0.18.4](../../packaging/frigate/examples/stable.yml): `detectors` + `model`.
- [Pinned development](../../packaging/frigate/examples/development.yml): `models`
  + device strings, with options supplied through environment variables.

Keep existing cameras, storage, network overrides, and integrations. Explicit
YAML/device options override `CORALBRIDGE_<FIELD>` environment values, which
otherwise override defaults. Unknown stable plugin fields and invalid static
settings fail startup. Development endpoints are non-shareable device instances.

| Adapter setting | Default | Meaning |
| --- | --- | --- |
| `endpoint` | `http://127.0.0.1:5555` | HTTP(S) origin, no credentials/path/query/fragment |
| `expected_model` | `efficientdet_lite0_320_ptq_edgetpu.tflite` | Model filename reported by health |
| `service_confidence` | omitted | Retains service threshold 0.45; override with [0,1] or environment `none` |
| `threshold` | 0.4 | Adapter post-filter, finite [0,1] |
| `truck_alias` | true | Map a service `truck` prediction to Frigate `car` |
| `reverse_labels` | `{}` | Explicit label-to-ID overrides; environment value is JSON |
| `detection_timeout` | 1 second | Absolute call deadline, maximum 1 second |
| `connect_timeout` | 0.2 seconds | Maximum connection budget |
| `status_path` | Per-PID/endpoint cache filename | Use an explicit writable local path for monitoring |

Both locked upstream label maps name IDs 2 and 7 `car`; explicitly choose
`reverse_labels: {car: 2}` or `CORALBRIDGE_REVERSE_LABELS='{"car":2}'`. Ambiguous
reverse maps are rejected rather than silently selecting an ID. Give multiple
configured detectors distinct status paths.

## Detection and failure contract

Input is contiguous RGB uint8 NHWC `[1,H,W,3]`, matching validated model dimensions.
The tested model is 320x320. The adapter uses Frigate's merged label map and legacy
Pillow JPEG defaults. It validates every response record, filters unknown/low-score
predictions individually, stable-sorts descending score, clamps boxes to image
bounds, skips degenerate boxes, caps at 20, and zero-pads fresh float32 `(20,6)`
output. Rows are `[class,score,ymin,xmin,ymax,xmax]`, normalized to transmitted
image dimensions. No NMS is added.

Scanning past unknown/low-score records, ordering, and boundary handling are
intentional corrections to legacy behavior. Parity checks separate those cases
from unchanged output; labels, scores, and counts matched the real TPU baseline.

A valid `success=true,predictions=[]` is an empty success. HTTP 200 with
`success=false`, malformed JSON/records, invalid geometry, or missing predictions
is a failure. One reusable connection permits one detection in flight; no inference
retry, redirect, or ambient proxy routing is allowed. Responses are bounded to
256 KiB and 1,000 predictions. The absolute deadline includes DNS, JPEG encoding,
health checks, body reads, and conversion, including continuously trickling peers.
After 25 seconds idle the next health probe opens a fresh connection before
the service's 30-second idle limit. If a reused connection drops during a
health GET, the adapter retries that GET once within the same deadline.
A timed-out worker cannot publish a late result or accumulate queued work.

TPU health is validated at startup, at least every second while used, and after
reconnection/failure. Model/dimensions and new-service process/model identity must
match; CPU inference is rejected. Older service versions lack per-response identity
and retain a bounded stale-health window. Use the strict new service for migration.

Expected runtime faults publish degraded status, increment failure counters, and
return a newly zeroed placeholder without terminating the detector. They do not
count as successful inference. Health probes back off 0.25, 0.5, 1, then 2 seconds,
without retrying the failed frame. Recovery requires valid TPU health and a
successful inference. Full NVR tests verified recovery within five seconds under
a continuing one-request/second stream, including 60-second outages and service
restarts, while capture/recording/detector processes stayed running.

## Monitor the detector

```sh
docker exec frigate python3 -m coralbridge.status /tmp/cache/coralbridge/detector.json
```

The atomic status file includes process/instance identity, readiness, heartbeat,
last attempts/success/health validation, fault category, and counters. A separate
0.5-second heartbeat handles idle cameras; state older than three seconds or a
missing/dead writer is unhealthy. The CLI waits up to one second only for a valid
transient `checking` state; degraded/stale/dead-writer state fails immediately.
Under continuous load it can report `observed_progress: true` when successful
inferences advance during that observation with the same writer and no new faults.
`ready` means health validated but no successful inference yet.

Use local runtime cache storage, not a network share. Writes are serialized,
bounded to 8 KiB, and cannot create an unbounded queue. Status I/O failure fails
closed and requires repairing the cache and restarting the detector.

Frigate's native result tensor has no failure envelope, so its UI cannot tell a
placeholder from an empty scene. Keep this detector check separate from the stock
Frigate health check. Do not automatically restart the whole NVR from detector
status. Endpoint DNS is cached after resolution; restart the detector after an
endpoint address change.

## Service configuration and API

Installed-service settings belong under `CoralBridge` in
`appsettings.Production.json`; relative model paths use the executable directory.
Enable strict TPU mode for this adapter. Merge these settings into the existing file.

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
[service operations](#windows-service-settings) for all limits and error codes.

## Windows service settings

`CoralBridge:BindAddress` and `Port` select one listener (default `0.0.0.0:5555`).
Relative model paths use the executable directory in Windows Service mode. Enable
`RequireEdgeTpu=true` for Frigate. Missing TPU or failed initialization returns
unready health; a native invocation fault fails closed until service restart.
Compatibility mode defaults to false for `RequireEdgeTpu` for existing clients,
but the Frigate adapter still refuses CPU results.

| Setting under `CoralBridge` | Default |
| --- | ---: |
| `MaxRequestBytes` / `MaxImageBytes` | 10 MiB / 8 MiB |
| `MaxImageDimension` / `MaxImagePixels` | 8192 / 16,000,000 |
| `MaxConcurrentRequests` | 4 |
| `QueueTimeoutMs` | 250 |
| `BodyReadTimeoutMs` / `BodyIdleTimeoutMs` | 2000 / 500 |

Admission precedes buffering/decode. Excess requests or invocation-queue expiry
return 503; invalid confidence/form/image data returns 400/413; oversized requests
return 413; body timeout returns 408. Cancellation is honored before native
invocation, which cannot be safely interrupted once entered. Legacy inference
errors retain HTTP 200 with `success=false`.

`/health` and detection responses add `instance_id`, model SHA-256 `model_id`,
TPU and strict-mode fields. `/stats` retains native invoke timing and adds bounded
pipeline timing/error metrics. Each timing series holds at most 2,048 samples;
cumulative counts are distinct from the rolling window. Handler request timing
excludes response serialization/network delivery. No filenames, image bodies,
private detection labels, or exception payloads are logged by the endpoint.

## Install, update, and roll back

For a first installation, publish before creating the service. Download the native
DLL/model as described in the README, then use elevated PowerShell:

```powershell
$installRoot = 'C:\CoralBridge'
if ((Get-Service CoralBridge -ErrorAction SilentlyContinue) -or
    (Test-Path -LiteralPath $installRoot)) { throw 'Existing installation: use the update procedure below.' }
$packagePath = Join-Path $env:LOCALAPPDATA ('CoralBridge/install/' + (Get-Date -Format yyyyMMdd-HHmmss))
dotnet publish src/CoralBridge.Service -c Release -r win-x64 --self-contained false -o $packagePath
if ($LASTEXITCODE -ne 0) { throw 'Publish failed.' }
New-Item -ItemType Directory -Path (Join-Path $packagePath 'models') -Force
Copy-Item models/efficientdet_lite0_320_ptq_edgetpu.tflite (Join-Path $packagePath 'models')
foreach ($name in @('edgetpu.dll', 'tensorflowlite_c.dll')) {
    if (-not (Test-Path -LiteralPath (Join-Path $packagePath $name))) { throw "Missing $name" }
}
Copy-Item -LiteralPath $packagePath -Destination $installRoot -Recurse
$binaryPath = '"' + (Join-Path $installRoot 'CoralBridge.Service.exe') + '" --CoralBridge:RequireEdgeTpu=true'
New-Service -Name CoralBridge -BinaryPathName $binaryPath -StartupType Automatic
Start-Service CoralBridge
Invoke-RestMethod http://localhost:5555/health
```

For an existing installation:

1. Build/test the prepared service package and derived image before downtime.
   Keep private copies of service files/configuration, registration/startup settings,
   exact native DLL/model hashes, Compose files, and the prior image identity.
2. Make a consistent Frigate database backup with SQLite's backup API, or stop
   only Frigate before copying its database/configuration directory. A live copy
   of the database file alone can miss WAL contents. Keep camera secrets and raw
   evidence out of Git and build contexts.
3. Preserve existing service model, thresholds, bind, and settings; enable strict
   TPU mode and remove obsolete `Kestrel:Endpoints` listener settings. Validate the
   new Frigate configuration in the derived image. Change only its image and
   detector mapping, retaining cameras, audio, recording, masks, integrations,
   network overrides, and storage. No upstream version upgrade is required.
4. Stop CoralBridge and verify its process exited before replacing service files.
   Start it and verify healthy strict TPU/model identity. Recreate only Frigate
   with the local image: `docker compose ... up -d --no-deps --pull never frigate`.
   Use the original project and override files. Never run two TPU-owning processes.
5. Verify all cameras process frames, recordings advance, live/audio streams work,
   detector status is healthy, TPU counters advance without native errors, database
   integrity holds, and automatic startup is preserved. Observe process stability.

If verification fails, stop the new Frigate and CoralBridge, verify the TPU owner
has exited, restore the saved service directory/configuration and prior detector/
Compose files, then start CoralBridge and recreate only Frigate with the retained
old image. Restore a compatible database backup if the upstream version changed.
Record exact file-restoration and Compose commands in the private rollback manifest;
service-start commands alone do not restore files or data. Keep backups until the
new deployment has passed observation.

Unit and configuration tests do not replace real TPU, private-fixture parity,
outage/recovery, and service-restoration checks. Those require a maintenance session
with private evidence, exclusive device ownership, and guaranteed restoration.
See [performance](performance.md) for the measured load and burst limitations.
