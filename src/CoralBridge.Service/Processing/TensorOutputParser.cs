using CoralBridge.Core;
using CoralBridge.Native;

namespace CoralBridge.Processing;

/// <summary>
/// Parses the post-processed SSD tensors used by the native detector. Call while holding
/// the interpreter lock: spans remain owned by TFLite and are never retained here.
/// </summary>
public static class TensorOutputParser
{
    /// <summary>Checks native storage before constructing a float span over it.</summary>
    public static void ValidateStorage(int type, nuint byteSize, bool hasData)
    {
        if (type != TfLiteInterop.kTfLiteFloat32 || byteSize % sizeof(float) != 0 ||
            byteSize / sizeof(float) > int.MaxValue || (byteSize > 0 && !hasData))
        {
            throw new InvalidDataException("Invalid output tensor storage.");
        }
    }

    public static List<Detection> Parse(ReadOnlySpan<float> boxes, ReadOnlySpan<float> classes,
        ReadOnlySpan<float> scores, ReadOnlySpan<float> countData, int originalWidth,
        int originalHeight, float confidenceThreshold)
    {
        if (originalWidth <= 0 || originalHeight <= 0 || !float.IsFinite(confidenceThreshold) ||
            confidenceThreshold is < 0 or > 1)
            throw new ArgumentOutOfRangeException(nameof(confidenceThreshold), "Invalid dimensions or threshold.");

        if (countData.Length != 1 || !float.IsFinite(countData[0]) || countData[0] < 0 ||
            MathF.Truncate(countData[0]) != countData[0] || (double)countData[0] > classes.Length ||
            (double)countData[0] > scores.Length || boxes.Length % 4 != 0 || (double)countData[0] > boxes.Length / 4)
            throw new InvalidDataException("Invalid output tensor lengths or count.");

        var count = (int)countData[0];
        var detections = new List<Detection>(count);
        for (var i = 0; i < count; i++)
        {
            var score = scores[i];
            var classValue = classes[i];
            if (!float.IsFinite(score) || score is < 0 or > 1 || !float.IsFinite(classValue) ||
                classValue < 0 || (double)classValue > int.MaxValue || MathF.Truncate(classValue) != classValue)
                throw new InvalidDataException("Invalid output tensor value.");

            // Validate even filtered rows so corrupt tensors do not become successful empty scenes.
            var ymin = Scale(boxes[i * 4], originalHeight);
            var xmin = Scale(boxes[i * 4 + 1], originalWidth);
            var ymax = Scale(boxes[i * 4 + 2], originalHeight);
            var xmax = Scale(boxes[i * 4 + 3], originalWidth);
            if (score < confidenceThreshold)
                continue;

            // Retain production order, class lookup and truncation; no new sorting, clamping or NMS.
            detections.Add(new Detection
            {
                Label = CocoLabels.GetLabel((int)classValue),
                Confidence = score,
                XMin = xmin,
                YMin = ymin,
                XMax = xmax,
                YMax = ymax
            });
        }
        return detections;
    }

    private static int Scale(float coordinate, int dimension)
    {
        var scaled = coordinate * dimension;
        if (!float.IsFinite(scaled) || (double)scaled < int.MinValue || (double)scaled > int.MaxValue)
            throw new InvalidDataException("Invalid output tensor coordinate.");
        return (int)scaled;
    }
}
