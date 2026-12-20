using System.Diagnostics;
using System.Security.Cryptography;
using CoralBridge.Native;
using CoralBridge.Native.SafeHandles;
using CoralBridge.Processing;

namespace CoralBridge.Core;

/// <summary>Object detector using TensorFlow Lite with Edge TPU acceleration.</summary>
public sealed class EdgeTpuDetector : IObjectDetector
{
    private readonly ILogger<EdgeTpuDetector> _logger;
    private readonly StatsCollector? _statsCollector;
    private readonly DetectionMetrics? _metrics;
    private readonly TfLiteModelHandle _model = null!;
    private readonly TfLiteOptionsHandle _options = null!;
    private readonly TfLiteInterpreterHandle _interpreter = null!;
    private readonly EdgeTpuDelegateHandle? _edgeTpuDelegate;
    private readonly object _inferenceLock = new();
    private readonly sbyte[]? _yoloScores;
    private readonly sbyte[]? _yoloBoxes;
    private bool _disposed;
    private string? _fault;

    public string ModelName { get; }
    public string ModelId { get; }
    public bool UsingEdgeTpu { get; }
    public int InputWidth { get; }
    public int InputHeight { get; }
    public bool IsReady => !Volatile.Read(ref _disposed) && Volatile.Read(ref _fault) is null;
    public string? Fault => Volatile.Read(ref _disposed) ? "disposed" : Volatile.Read(ref _fault);

    public EdgeTpuDetector(string modelPath, ILogger<EdgeTpuDetector> logger,
        StatsCollector? statsCollector = null, bool requireEdgeTpu = false, DetectionMetrics? metrics = null)
    {
        _logger = logger;
        _statsCollector = statsCollector;
        _metrics = metrics;
        ModelName = Path.GetFileName(modelPath);
        using (var modelFile = File.OpenRead(modelPath))
            ModelId = Convert.ToHexStringLower(SHA256.HashData(modelFile));

        try
        {
            NativeLibraryLoader.Initialize();
            _model = TfLiteModelHandle.CreateFromFile(modelPath);
            _options = TfLiteOptionsHandle.Create();
            _options.SetNumThreads(Environment.ProcessorCount);
            string? runtimeVersion = null;
            var deviceTypeStr = "CPU";
            try
            {
                runtimeVersion = EdgeTpuInterop.GetVersion();
                var (delegateHandle, deviceType) = EdgeTpuDelegateHandle.CreateForAnyDevice();
                _edgeTpuDelegate = delegateHandle;
                if (_edgeTpuDelegate != null)
                {
                    _options.AddDelegate(_edgeTpuDelegate.DangerousGetHandle());
                    UsingEdgeTpu = true;
                    deviceTypeStr = deviceType?.ToString() ?? "Unknown";
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Edge TPU initialization failed ({ExceptionType})", ex.GetType().Name);
            }

            if (requireEdgeTpu && !UsingEdgeTpu)
                throw new InvalidOperationException("Strict TPU mode requires an available Edge TPU.");
            if (!UsingEdgeTpu)
                _logger.LogWarning("Compatibility mode permits CPU inference; strict TPU mode is disabled");

            _interpreter = TfLiteInterpreterHandle.Create(_model, _options);
            _interpreter.AllocateTensors();
            if (_interpreter.GetInputTensorCount() != 1)
                throw new InvalidDataException("Expected one RGB uint8 input tensor.");
            var inputTensor = _interpreter.GetInputTensor(0);
            if (inputTensor == IntPtr.Zero || TfLiteInterop.TfLiteTensorType(inputTensor) != TfLiteInterop.kTfLiteUInt8)
                throw new InvalidDataException("Expected RGB uint8 input tensor.");
            var dims = _interpreter.GetTensorDimensions(inputTensor);
            if (dims.Length != 4 || dims[0] != 1 || dims[3] != 3 || dims[1] <= 0 || dims[2] <= 0 ||
                dims[1] > 8192 || dims[2] > 8192 || (long)dims[1] * dims[2] > 16_000_000)
                throw new InvalidDataException("Expected bounded NHWC input tensor [1,H,W,3].");
            InputHeight = dims[1];
            InputWidth = dims[2];
            if (TfLiteInterop.TfLiteTensorByteSize(inputTensor) != (nuint)checked(InputWidth * InputHeight * 3))
                throw new InvalidDataException("Input tensor size does not match its dimensions.");
            if (ModelId == YoloSlimDecoder.ModelHash)
            {
                if (!UsingEdgeTpu || InputWidth != 320 || InputHeight != 320 || _interpreter.GetOutputTensorCount() != 2)
                    throw new InvalidDataException("Expected YOLOv9 Slim on Edge TPU with two outputs.");
                ValidateYoloOutput(0, 18);
                ValidateYoloOutput(1, 4);
                _yoloScores = new sbyte[YoloSlimDecoder.ScoreBytes];
                _yoloBoxes = new sbyte[YoloSlimDecoder.BoxBytes];
            }
            else
            {
                if (_interpreter.GetOutputTensorCount() != 4)
                    throw new InvalidDataException("Expected four post-processed output tensors.");
                for (var index = 0; index < 4; index++)
                    ValidateOutputTensor(index);
            }
            _statsCollector?.SetDeviceInfo(deviceTypeStr, UsingEdgeTpu, ModelName, runtimeVersion);
            _logger.LogInformation("Detector initialized with Edge TPU: {UsingEdgeTpu}", UsingEdgeTpu);
        }
        catch
        {
            // Initialization may fail after any handle was acquired. Release dependents first.
            _interpreter?.Dispose();
            _edgeTpuDelegate?.Dispose();
            _options?.Dispose();
            _model?.Dispose();
            throw;
        }
    }

    private void ValidateYoloOutput(int index, int channels)
    {
        var tensor = _interpreter.GetOutputTensor(index);
        if (tensor == IntPtr.Zero || TfLiteInterop.TfLiteTensorType(tensor) != TfLiteInterop.kTfLiteInt8 ||
            TfLiteInterop.TfLiteTensorByteSize(tensor) != (nuint)(2100 * channels) ||
            !_interpreter.GetTensorDimensions(tensor).SequenceEqual(new[] { 1, 2100, channels }))
            throw new InvalidDataException($"Unexpected YOLO output {index}.");
    }

    public DetectionResult Detect(ReadOnlySpan<byte> imageData, int originalWidth, int originalHeight,
        float confidenceThreshold = 0.45f, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!IsReady)
            return DetectionResult.Fail("Detector is not ready.");
        var expectedSize = checked(InputWidth * InputHeight * 3);
        if (imageData.Length != expectedSize || originalWidth <= 0 || originalHeight <= 0 ||
            !float.IsFinite(confidenceThreshold) || confidenceThreshold is < 0 or > 1)
            return DetectionResult.Fail("Invalid inference input.");

        try
        {
            long inferenceTimeMs;
            List<Detection> detections;
            // Invoke and all native output reads share this lock. No native span escapes.
            lock (_inferenceLock)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (!IsReady)
                    return DetectionResult.Fail("Detector is not ready.");
                _interpreter.CopyToInputTensor(0, imageData);
                cancellationToken.ThrowIfCancellationRequested();
                var invokeStarted = Stopwatch.GetTimestamp();
                double invokeMilliseconds;
                try
                {
                    _interpreter.Invoke();
                }
                finally
                {
                    invokeMilliseconds = Stopwatch.GetElapsedTime(invokeStarted).TotalMilliseconds;
                    _metrics?.Record("invoke", invokeMilliseconds);
                }
                inferenceTimeMs = (long)invokeMilliseconds;
                var parseStarted = Stopwatch.GetTimestamp();
                try
                {
                    if (_yoloScores != null && _yoloBoxes != null)
                    {
                        ValidateYoloOutput(0, 18);
                        ValidateYoloOutput(1, 4);
                        _interpreter.CopyFromOutputTensor(0, System.Runtime.InteropServices.MemoryMarshal.AsBytes(_yoloScores.AsSpan()));
                        _interpreter.CopyFromOutputTensor(1, System.Runtime.InteropServices.MemoryMarshal.AsBytes(_yoloBoxes.AsSpan()));
                        detections = YoloSlimDecoder.Decode(_yoloScores, _yoloBoxes, confidenceThreshold)
                            .Select(box => new Detection
                            {
                                Label = YoloSlimDecoder.GetLabel(box.Label),
                                Confidence = box.Score,
                                XMin = (int)(box.X1 * originalWidth),
                                YMin = (int)(box.Y1 * originalHeight),
                                XMax = (int)(box.X2 * originalWidth),
                                YMax = (int)(box.Y2 * originalHeight)
                            }).ToList();
                    }
                    else
                    {
                        for (var index = 0; index < 4; index++)
                            ValidateOutputTensor(index);
                        detections = TensorOutputParser.Parse(
                            _interpreter.GetOutputTensorDataAsFloat(0),
                            _interpreter.GetOutputTensorDataAsFloat(1),
                            _interpreter.GetOutputTensorDataAsFloat(2),
                            _interpreter.GetOutputTensorDataAsFloat(3),
                            originalWidth, originalHeight, confidenceThreshold);
                    }
                }
                finally
                {
                    _metrics?.Record("parse", Stopwatch.GetElapsedTime(parseStarted).TotalMilliseconds);
                }
            }
            _statsCollector?.RecordInference(inferenceTimeMs, success: true);
            return DetectionResult.Ok(detections, inferenceTimeMs);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Volatile.Write(ref _fault, "inference_failed");
            _statsCollector?.SetUnavailable();
            _logger.LogError("Native detection failed ({ExceptionType})", ex.GetType().Name);
            _statsCollector?.RecordInference(0, success: false);
            return DetectionResult.Fail("Detection failed.");
        }
    }

    private void ValidateOutputTensor(int index)
    {
        var tensor = _interpreter.GetOutputTensor(index);
        if (tensor == IntPtr.Zero)
            throw new InvalidDataException("Missing output tensor.");
        TensorOutputParser.ValidateStorage(TfLiteInterop.TfLiteTensorType(tensor),
            TfLiteInterop.TfLiteTensorByteSize(tensor), TfLiteInterop.TfLiteTensorData(tensor) != IntPtr.Zero);
    }

    public void Dispose()
    {
        lock (_inferenceLock)
        {
            if (_disposed) return;
            Volatile.Write(ref _disposed, true);
            _interpreter.Dispose();
            _edgeTpuDelegate?.Dispose();
            _options.Dispose();
            _model.Dispose();
        }
        _logger.LogInformation("Detector disposed");
    }
}
