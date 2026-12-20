# Performance and operating limits

The retained JPEG/HTTP adapter met the accepted **50 ms end-to-end p95** ceiling
at an evenly scheduled **10 requests/s** on the tested host. The aspirational
27 ms target was not met. Model, runtime, confidence thresholds, and image format
were unchanged. These measurements are not a guarantee for every deployment or
for simultaneous bursts.

For the later PCIe model trials, see [Coral benchmarks and configuration advice](coral-benchmarks.md).

## Representative load

Measured on 2026-10-24 with EfficientDet Lite0 320 EdgeTPU, the retained Windows
native runtime, .NET 10, and the pinned stable Frigate container (Python 3.11.2,
NumPy 1.26.4). The host was a Ryzen 7 7800X3D with RTX 5080 video work active;
inference used only the Coral TPU.

The accelerator is the Coral M.2 B+M-key 2280 module, using PCIe Gen2 x1.
Google specifies a peak 4 TOPS of int8 compute and 2 TOPS per watt for the Edge
TPU; those ratings are not model-specific frame rates or whole-host power
measurements. Its specified operating range is -20 to +85 C, subject to thermal
management; -40 to +85 C is the storage range. These tests retained a conservative
75 C abort threshold. See the [official datasheet v1.5](https://gweb-coral-full.uc.r.appspot.com/static/files/Coral-M2-datasheet.pdf).

Each row contains 1,000 successful calls after 50 excluded warmups, alternating
one positive and two empty private tensors. All **6,000/6,000 calls succeeded**
with no timeouts, drops, skipped frames, or native failures, at 10 successful
requests/s. Independent semantic checks preserved classes, scores, and counts;
the declared box-boundary correction was checked separately.

| Trial | Adapter / service | p50 ms | p95 ms | p99 ms | Maximum ms | Calls >50 ms |
| --- | --- | ---: | ---: | ---: | ---: | ---: |
| 1 | Legacy / original | 26.00 | 29.47 | 42.35 | 50.20 | 1 |
| 1 | New / original | 26.18 | 30.97 | 44.55 | 50.44 | 1 |
| 1 | New / staged | 26.33 | 28.20 | 29.98 | 37.22 | 0 |
| 2 | Legacy / original | 26.06 | 29.02 | 46.40 | 51.22 | 1 |
| 2 | New / original | 26.28 | 28.24 | 43.82 | 52.59 | 1 |
| 2 | New / staged | 26.59 | 28.57 | 30.01 | 33.20 | 0 |

Both new-adapter variants met the paired nonregression limits: p95 and p99 each
at most 110% of the matching legacy trial, with no throughput loss. Staged p95
bootstrap 95% confidence intervals were 27.91-28.38 ms and 28.33-28.78 ms; p99
intervals were 29.16-31.35 ms and 29.36-30.71 ms. Fixed-seed per-run intervals do
not cover all between-run activity variation. No outliers were removed. Two
complete paired trials were accepted; this is not a three-trial claim.

Timing starts at adapter entry and ends after response/tensor validation.
Scheduled-arrival-to-completion p95 was 28.36/28.74 ms for staged runs, exposing
producer queueing rather than resetting the schedule after slow calls. The
producer queue was capped at three. Short 1 and 5 requests/s checks also passed.

Original-service runs additionally shared the TPU with live production inference;
staged runs did not, although video processing stayed active. This is a comparison
confound, so current-versus-staged differences cannot be attributed solely to
service code. A short pre-run observation peaked at 4.1 detection fps, not a
lifetime peak claim. The test rate stayed at 10 requests/s. Maximum paired-run
TPU temperature was 53.3 C, below the predeclared 75 C abort threshold.

## Burst and overload behavior

The 50 ms result is **not a simultaneous-request guarantee**. Three clients
arriving together serialize on one TPU. A 30-second test at 10 total requests/s
completed all 300 calls without errors, but reached **80.82 ms p95** and
86.29 ms p99. Sub-50 ms tails under that burst pattern require a separate capacity
or admission-policy decision.

Single-client capacity was 37.26 requests/s over 20 seconds (746 calls). At 1.2x
that offered rate for 60 seconds, the bounded producer completed 2,259 requests
and explicitly dropped 424 of 2,683 arrivals. There were no HTTP or native errors.
Scheduled-arrival p95 reached 106.09 ms; successful adapter-call p95 was 28.41 ms.
Producer drops are not service-level 503 rejections, and overload tails are not
an accepted-latency claim. Recovery at 10 requests/s completed 50/50 calls at
28.27 ms p95. Maximum temperature across those checks was 55.8 C.

## Timing breakdown

A separate 100-call diagnostic added timing probes and was excluded from the
acceptance table. Service summaries include 50 warmup calls.

| Operation | Median ms | Measurement boundary |
| --- | ---: | --- |
| Native invocation | 24.33 | Excludes input copying |
| Service preprocessing | 0.91 | Metadata/decode/resize/copy combined |
| JPEG encoding | 0.29 | Adapter encoding call |
| Status publication | 0.22 | Each acknowledged write; two per successful frame |
| Health HTTP request | 0.89 | Periodic, not every frame |
| Detection HTTP request | 26.37 | Includes service execution and transfer |
| Output conversion | 0.018 | Adapter conversion call |

Service request timing ends before response serialization/network write. Its
bounded rolling metrics are not matched per-frame traces. Transfer and individual
copy costs were not separately resolved; subtracting unmatched percentiles would
not measure them. Health/status instrumentation remained enabled, with status
files on the runtime tmpfs cache.

Local deployment verification confirmed strict TPU readiness, successful live
inference with zero adapter failures, active cameras, media tracks, recording
progress, and database integrity. The monitoring CLI also passed under continuous
load. This live observation is separate from the controlled 10-request/second
measurements; a controlled ten-minute soak was not run.

WebSockets/gRPC, raw RGB, and additional status/serialization optimization are
deferred. Native invocation dominates the measured cost. JPEG and explicit failure
reporting remain the supported baseline; any raw path would need separate accuracy
and malformed-input validation. See [adapter operations](adapter.md) for deployment,
monitoring, rollback, and the distinction between unit and actual hardware checks.
