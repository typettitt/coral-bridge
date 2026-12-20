# How fast can one Coral go?

**December 20, 2026 · Windows x64 · one M.2 PCIe Edge TPU · 320 × 320 RGB**

On the same 1,024 images, switching from EfficientDet Lite0 to
[YOLOv9s Slim v2.2](https://github.com/dbro/frigate-detector-edgetpu-yolo9/releases/tag/v2.2)
saved **17.78 ms per call at the median**. The faster model also found 90 more
annotated people overall. That makes it our first candidate for a camera trial.
Lite0 remains the default.

## Which settings should I use?

| Goal | Starting point | Why |
| --- | --- | --- |
| Reliable everyday use | [Stable Frigate example](../../packaging/frigate/examples/stable.yml) with Lite0, one detector per Coral and strict TPU mode | This combination has [Docker load and burst measurements](performance.md). Three simultaneous clients reached 80.82 ms p95 on one device. |
| Faster person detection | Test Slim v2.2 in an isolated build with the [Slim decoder](../../src/CoralBridge.Service/Processing/YoloSlimDecoder.cs). Keep the same RGB input and thresholds initially. | Best latency and held-out person recall in this trial. Only 18 output classes. Check the labels you track. |
| Many small or distant people | Review the actual motion crops at 320 × 320 before raising detection FPS. | Even Slim found only 71 of 714 small people. Extra frames cannot restore missing detail in a crop. |
| Fewer nuisance alerts | Compare false alerts per camera-hour on separate footage before changing filters. | A confidence score can behave differently across models. MobileDet produced 384 false positives at 0.50 versus 60 for Lite0 in the direct test. |

For a first trial, keep the [adapter settings](adapter.md) at `service_confidence: null`
(service default 0.45), `threshold: 0.4`, NHWC RGB integer input and 320 × 320.
Leave tracking, zones and motion settings unchanged. The **0.50** below is a
single-frame person scoring rule. Keep it separate from Frigate's temporal
threshold for confirming a tracked object.

### Trying Slim safely

Use the exact `yolov9-s-relu6-sl22_320_int8_edgetpu.tflite` from the linked release.
Verify SHA-256 `97570c0de7431f1e1f68578c1656ea65aff2626daaee9a724f69c5326270c06d`.
The decoder selects by file hash and checks both signed output tensor shapes.
Other YOLO exports may need different decoders. The original v1.1.0 service
lacks this decoder. Model weights are distributed separately by their authors.

1. Save the working service configuration, Frigate configuration and Lite0 file. Use a spare device or plan a detection outage on a single Coral.
2. Point `CoralBridge:ModelPath` at the verified file, set `CoralBridge:RequireEdgeTpu` to true and set the adapter's `expected_model` to the exact filename. Retain the trusted network restrictions.
3. Check `/health` for the expected `model_id`, `strict_tpu` and `using_edgetpu`. Verify successful calls increase in both `/stats` and the [Frigate detector status](adapter.md). Watch unmapped labels.
4. Replay identical day, night, rain, empty-scene and distant-person clips. Compare missed events, false alerts per hour, time to first confirmed detection, p95, dropped frames and temperature. Tune on one group of clips and decide on a separate group.
5. Restore both configurations and the previous service if alerts regress or health fails. Confirm successful calls resume. A running container alone cannot establish detector health.

## What a detector call costs

Windows loopback, one request at a time. The clock starts at Python adapter entry
and ends at the returned Frigate tensor. It includes JPEG encoding, status writes,
HTTP, service preprocessing, TPU work, decoding and response validation.

| Model | Median | p95 | p99 | Sampled peak |
| --- | ---: | ---: | ---: | ---: |
| Lite0 | 27.51 ms | 29.97 ms | 31.97 ms | 52.6 °C |
| Slim v2.2 | **9.73 ms** | **12.78 ms** | **14.18 ms** | 54.6 °C |

Median latency fell **64.6%** and p95 fell **57.4%**. No Docker networking,
camera decoding, motion selection, queueing from other clients or tracking was
timed. These numbers cannot predict alert latency or sustainable camera count.

An initial attempt stopped on an adapter error. Its cause was unconfirmed.
The completed trial allowed bounded retries on Windows status-file permission
errors, included in timing. Lite0 retried once and Slim zero times. Both completed
1,056 calls including warmups with zero detector failures. The adapter skipped one
unmapped Slim prediction. [Loopback results](results/pci-http.json)

## Did faster detection miss more people?

Same loopback calls, 1,908 annotated people. We matched predictions in descending
score order to one unused person box at IoU ≥ 0.50. Small boxes occupy less than
1% of a crop.

| Model | Found | Missed | False positives | Recall | Precision | Small found |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Lite0 | 741 | 1,167 | 61 | 38.84% | 92.39% | 32 |
| Slim v2.2 | 831 | 1,077 | 57 | 43.55% | 93.58% | 71 |

Slim found more people on 102 images, fewer on 37 and the same number on 885.
The paired 95% bootstrap interval for recall change was **+3.14 to +6.66
percentage points**. Precision change ranged from −0.67 to +3.02 points,
so the evidence for better precision is inconclusive. Each of 1,000 resamples
draws paired images with replacement using seed 20261220.

## Where the time went

The direct test starts with resident JPEG-decoded RGB and times input copy,
native invocation, output transfer and decoding. Lite0 spent 22.55 ms of its
22.58 ms median inside the native call, which includes host operators.
This explains why changing the graph had more potential than trimming HTTP.

| [Direct results](results/pci-screen.json) | Median | p95 | p99 | Held-out score cutoff | Held-out recall | Held-out false positives |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Lite0 | 22.58 ms | 24.76 ms | 26.05 ms | 0.50 | 40.87% | 27 |
| Slim v2.2 | 5.72 ms | 5.86 ms | 6.12 ms | 0.50 | 45.41% | 26 |
| MobileDet | 6.89 ms | 7.54 ms | 7.92 ms | 0.625 | 38.40% | 42 |

We used 496 images to select each cutoff maximizing true positives at or above
0.50 within Lite0's budget of 33 false positives. We kept score ties together.
The other 528 images contained 1,013 people. Slim found 460 versus Lite0's 414.
MobileDet exceeded the budget on unseen images. Direct scoring uses floating
boxes and simulated adapter filtering. Loopback includes service pixel rounding
and a separate JPEG decode. Compare rows within each table.

**Can we keep Lite0 and optimize the CPU work?** A [separate experiment](results/pci-split.json)
used AVX2 to collapse 90 class scores into person and best competing class
before suppression. Alternating original, modified, modified, original on 256
full-image fixtures reduced median time from about 22.7 to 18.9 ms. Person
flags, scores and boxes matched exactly on those fixtures. Other class identities
are lost, so this remains a person-only experiment.

## How to repeat the comparison

- Use [Google Coral models](https://github.com/google-coral/test_data/tree/104342d2d3480b3e66203073dac24f4e2dbb4c41) and the pinned Slim release. Full hashes are in the results. The host ran .NET 10 and Edge TPU runtime 14.
- Take the first 512 records of each sorted validation shard from the [pinned COCO mirror](https://huggingface.co/datasets/detection-datasets/coco/tree/cf0b22332314a937e9dc8a1957b21725430bb41d/data). Center-crop to the shorter side with integer offsets, clip annotations, drop empty boxes, resize RGB bilinearly and use Pillow's default JPEG encoding. For calibration use the first SHA-256 byte of the decimal image ID below 128.
- Exclude 32 warmups per model, then time 1,024 sequential calls with nearest-rank percentiles. Direct order was Lite0, Slim, MobileDet. Loopback order was Slim, Lite0. A separate low-priority CPU experiment overlapped the direct test. Sampled temperatures stayed below the 75 °C stop limit.
- The Slim decoder matched an independent NumPy/OpenCV check on 188 ordered predictions from 64 captured outputs. This covers only the tested outputs.
- This is a single pass per model on one PCIe device. The mirror lacks crowd flags, the subset is ordered and public images may overlap training data. These figures describe this sample only. They are neither official COCO scores nor a measure of security-camera alert quality.
