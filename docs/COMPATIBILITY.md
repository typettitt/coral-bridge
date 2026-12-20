# Compatibility

## Frigate adapter

The stable build pins **0.18.4** (`e078001`). The stable adapter passed a configuration
and HTTP check plus a live Windows PCIe Slim trial. An idle health probe after
32 seconds reconnected successfully. The earlier fault tests below apply only
to the listed revisions.

The dedicated `coralbridge` plugin was qualified in complete pinned Frigate
images, including real TPU inference, positive/empty outputs, injected faults,
a 60-second outage, and Windows service restart/recovery. Capture, recording,
and detector processes remained running during expected faults.

| Environment | Source revision | Configuration | Result |
| --- | --- | --- | --- |
| Stable 0.18.2 TensorRT | `cfa08c56b23d23280c3d0a218e5a43182c97445b` | `detectors` + `model` | Passed |
| Same stable image with DeepStack removed | Same revision | `detectors` + `model` | Passed; no legacy-plugin dependency |
| Pinned development 0.19 | `04c62c2ce3c458d1f8a3e61c45fb08c3c51b109a` | `models` + device strings | Passed |

Development compatibility applies to that exact commit, not arbitrary future
0.19 releases. Immutable image identities and dependencies are in
[image provenance](frigate/adapter.md#build-and-configure) and the
[base lock](../packaging/frigate/base-images.lock.json). Stable and development
have [separate examples](../packaging/frigate/examples/).

Repeat the configuration/runner matrix when the adapter, image, or upstream
revision changes. Repeat full NVR fault/recovery and actual-TPU qualification for
changes to inference, transport, readiness, model handling, or runtime dependencies.
Keep model/runtime hashes, private baseline outputs, and rollback artifacts.

## Windows native inference

The retained working combination is:

- `tensorflowlite_c.dll` 2.4.1 from
  [ValYouW/tflite-dist v2.4.1](https://github.com/ValYouW/tflite-dist/releases/tag/v2.4.1).
- Coral `edgetpu.dll` build dated July 20, 2021, runtime version 14.
- EfficientDet Lite0 320 Edge TPU (default) or the exact
  [Slim v2.2 model](frigate/coral-benchmarks.md#trying-slim-safely) (experimental).
  Both use 320 × 320 RGB uint8 NHWC input.

The repository does not distribute the model or TensorFlow Lite DLL. Preserve
your validated binaries during service updates. The Frigate adapter rejects
CPU fallback and model/dimension mismatches.

| Edge TPU runtime | TensorFlow Lite C library | Recorded result |
| --- | --- | --- |
| July 20, 2021 / version 14 | 2.4.1 | Working TPU delegation |
| Same runtime | 2.17.1 | Failed delegate invocation |

The failed 2.17.1 combination produced unresolved `EdgeTpuDelegateForCustomOp`
errors. Adding the delegate before interpreter creation and attempting
`TfLiteInterpreterModifyGraphWithDelegate` did not make that combination work.
This is evidence about those tested binaries, not a claim that every newer
TensorFlow Lite build is incompatible. The retained C API path adds the delegate
before creating and allocating the interpreter.

Historical 15-25 ms figures described short native-invocation measurements with
earlier setups; they are not an end-to-end Frigate guarantee. Current model-specific
measurements and burst limitations are in [performance](frigate/performance.md).

## Retest before changing versions

Native-library and model upgrades require validation of tensor types, dimensions,
output parsing, label semantics, accuracy, TPU health, and sustained inference.
Do not silently substitute a CPU detector or a different model to make a deployment
start. The current adapter retains JPEG and the existing model/runtime; raw
transport and alternative protocols are deferred.

For operational checks and rollback, see [service operations](frigate/adapter.md).
