using System;
using System.Runtime.Intrinsics;

namespace CoralBridge.Processing;

public readonly record struct YoloBox(int Label, float Score, float X1, float Y1, float X2, float Y2);

// dbro v2.2 320x320, 18 score channels and directly regressed LTRB distances.
// Fixed model-specific constants, no detector or runtime initialization.
public static class YoloSlimDecoder
{
    public const string ModelHash = "97570c0de7431f1e1f68578c1656ea65aff2626daaee9a724f69c5326270c06d";
    public const int ScoreBytes = Rows * Classes;
    public const int BoxBytes = Rows * 4;
    private static readonly string[] Labels = ["person", "bicycle", "car", "motorcycle", "airplane", "bus",
        "train", "truck", "boat", "bird", "cat", "dog", "horse", "sheep", "cow", "elephant", "bear", "animal"];

    public static string GetLabel(int id) => Labels[id];

    const int Rows = 2100, Classes = 18, Limit = 20;
    const float ScoreScale = 0.028957100585103035f;
    const float BoxScale = 0.07361384481191635f;
    const int ScoreZero = 10, BoxZero = -125;
    private static readonly float[] Probabilities = Enumerable.Range(-128, 256)
        .Select(q => (float)(1d / (1d + Math.Exp(-(q - ScoreZero) * (double)ScoreScale)))).ToArray();

    readonly record struct Rect(double X, double Y, double Right, double Bottom, double Area);

    static bool Suppressed(Rect a, ReadOnlySpan<Rect> accepted)
    {
        foreach (var b in accepted)
        {
            double total = a.Area + b.Area;
            if (total == 0) return true;
            double w = Math.Min(a.Right, b.Right) - Math.Max(a.X, b.X);
            if (w <= 0) continue;
            double h = Math.Min(a.Bottom, b.Bottom) - Math.Max(a.Y, b.Y);
            if (h <= 0) continue;
            double intersection = w * h;
            if ((float)(intersection / (total - intersection)) > .4f) return true;
        }
        return false;
    }

    static float Distance(int raw) => Math.Max(0, raw - BoxZero) * BoxScale;

    public static YoloBox[] Decode(sbyte[] scores, sbyte[] boxes, float cutoff)
    {
        if (scores.Length != Rows * Classes || boxes.Length != Rows * 4)
            throw new ArgumentException("Expected v2.2 [2100,18] and [2100,4] tensors.");
        if (!(cutoff >= 0 && cutoff <= 1)) throw new ArgumentOutOfRangeException(nameof(cutoff));
        if (cutoff == 1) return [];

        // Compare quantized probabilities directly so an exact cutoff is inclusive.
        int first = -128;
        while (first <= 127 && Probabilities[first + 128] < cutoff) first++;
        if (first > 127) return [];

        Span<short> heads = stackalloc short[256];
        heads.Fill(-1);
        Span<short> next = stackalloc short[Rows];
        Span<byte> labels = stackalloc byte[Rows];
        var threshold = Vector128.Create((sbyte)first);
        // Reverse insertion preserves scan order within each tied score.
        // Overlap two loads so the final row never reads past the end.
        for (int row = Rows - 1; row >= 0; row--)
        {
            int start = row * Classes;
            var a = Vector128.LoadUnsafe(ref scores[start]);
            var b = Vector128.LoadUnsafe(ref scores[start + 2]);
            if (!Vector128.GreaterThanOrEqualAny(Vector128.Max(a, b), threshold)) continue;
            int label = 0;
            int best = scores[start];
            for (int k = 1; k < Classes; k++)
            {
                int value = scores[start + k];
                if (value > best) { label = k; best = value; }
            }
            labels[row] = (byte)label;
            next[row] = heads[best + 128];
            heads[best + 128] = (short)row;
        }

        Span<YoloBox> output = stackalloc YoloBox[Limit];
        Span<Rect> accepted = stackalloc Rect[Limit];
        int count = 0;
        for (int q = 127; q >= first; q--)
        {
            if (heads[q + 128] < 0) continue;
            float probability = Probabilities[q + 128];
            for (int row = heads[q + 128]; row >= 0; row = next[row])
            {
                int stride = row < 1600 ? 8 : row < 2000 ? 16 : 32;
                int grid = 320 / stride;
                int cell = row < 1600 ? row : row < 2000 ? row - 1600 : row - 2000;
                float x = cell % grid + .5f;
                float y = cell / grid + .5f;
                int i = row * 4;
                float x1 = (x - Distance(boxes[i])) * stride;
                float y1 = (y - Distance(boxes[i + 1])) * stride;
                float x2 = (x + Distance(boxes[i + 2])) * stride;
                float y2 = (y + Distance(boxes[i + 3])) * stride;
                double w = x2 - x1, h = y2 - y1;
                var rect = new Rect(x1, y1, x1 + w, y1 + h, w * h);
                if (Suppressed(rect, accepted[..count])) continue;
                accepted[count] = rect;
                output[count++] = new YoloBox(labels[row], probability, x1 / 320f, y1 / 320f, x2 / 320f, y2 / 320f);
                if (count == Limit) return output.ToArray();
            }
        }
        return output[..count].ToArray();
    }
}
