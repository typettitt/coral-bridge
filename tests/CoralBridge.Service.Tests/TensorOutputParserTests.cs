using CoralBridge.Native;
using CoralBridge.Processing;
using Xunit;

namespace CoralBridge.Service.Tests;

public class TensorOutputParserTests
{
    [Fact]
    public void PreservesProductionOrderUnknownLabelsTruncationAndThreshold()
    {
        var result = TensorOutputParser.Parse(
            [0.1f, 0.2f, 0.8f, 1.1f, 0, 0, 1, 1, 0, 0, 1, 1],
            [11, 0, 2], [0.45f, 0.95f, 0.44f], [3], 101, 51, 0.45f);
        Assert.Equal(2, result.Count);
        Assert.Equal("class_11", result[0].Label);
        Assert.Equal("person", result[1].Label);
        Assert.Equal(20, result[0].XMin);
        Assert.Equal(5, result[0].YMin);
        Assert.Equal(111, result[0].XMax);
        Assert.Equal(40, result[0].YMax);
    }

    [Fact]
    public void ZeroCountIsSuccessfulEmptyIncludingEmptyTensors()
    {
        Assert.Empty(TensorOutputParser.Parse([], [], [], [0], 1, 1, 0));
    }

    [Fact]
    public void ReturnedResultsOwnTheirValues()
    {
        float[] boxes = [0, 0, 1, 1];
        float[] scores = [0.8f];
        var first = TensorOutputParser.Parse(boxes, [0], scores, [1], 320, 320, 0);
        Array.Clear(boxes);
        Array.Clear(scores);
        Assert.Equal(320, first[0].XMax);
        Assert.Equal(0.8f, first[0].Confidence);
    }

    public static IEnumerable<object[]> InvalidCounts => new[]
    {
        new object[] { Array.Empty<float>() },
        new object[] { new float[] { 0, 0 } },
        new object[] { new float[] { float.NaN } },
        new object[] { new float[] { float.PositiveInfinity } },
        new object[] { new float[] { -1 } },
        new object[] { new float[] { 0.5f } },
        new object[] { new float[] { 2 } },
        new object[] { new float[] { float.MaxValue } }
    };

    [Theory]
    [MemberData(nameof(InvalidCounts))]
    public void RejectsMalformedCounts(float[] count)
    {
        Assert.Throws<InvalidDataException>(() => TensorOutputParser.Parse(
            [0, 0, 1, 1], [0], [0.9f], count, 320, 320, 0.45f));
    }

    [Theory]
    [InlineData(3, 1, 1)]
    [InlineData(4, 0, 1)]
    [InlineData(4, 1, 0)]
    [InlineData(5, 1, 1)]
    public void RejectsTensorLengthMismatch(int boxes, int classes, int scores)
    {
        Assert.Throws<InvalidDataException>(() => TensorOutputParser.Parse(
            new float[boxes], new float[classes], new float[scores], [1], 320, 320, 0.45f));
    }

    [Theory]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    [InlineData(-0.1f)]
    [InlineData(1.1f)]
    public void RejectsMalformedScores(float score)
    {
        Assert.Throws<InvalidDataException>(() => TensorOutputParser.Parse(
            [0, 0, 1, 1], [0], [score], [1], 320, 320, 0.45f));
    }

    [Theory]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    [InlineData(-1)]
    [InlineData(1.5f)]
    [InlineData(float.MaxValue)]
    public void RejectsMalformedClasses(float classId)
    {
        Assert.Throws<InvalidDataException>(() => TensorOutputParser.Parse(
            [0, 0, 1, 1], [classId], [0.9f], [1], 320, 320, 0.45f));
    }

    [Theory]
    [InlineData(float.NaN)]
    [InlineData(float.NegativeInfinity)]
    [InlineData(float.MaxValue)]
    public void RejectsMalformedBoxesEvenBelowThreshold(float coordinate)
    {
        Assert.Throws<InvalidDataException>(() => TensorOutputParser.Parse(
            [0, coordinate, 1, 1], [0], [0.1f], [1], 320, 320, 0.45f));
    }

    [Theory]
    [InlineData(0, 320, 0.45f)]
    [InlineData(320, -1, 0.45f)]
    [InlineData(320, 320, float.NaN)]
    [InlineData(320, 320, -1)]
    [InlineData(320, 320, 2)]
    public void RejectsInvalidDimensionsAndThreshold(int width, int height, float threshold)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => TensorOutputParser.Parse(
            [], [], [], [0], width, height, threshold));
    }

    [Theory]
    [InlineData(TfLiteInterop.kTfLiteInt32, 4, true)]
    [InlineData(TfLiteInterop.kTfLiteFloat32, 3, true)]
    [InlineData(TfLiteInterop.kTfLiteFloat32, 4, false)]
    public void RejectsInvalidNativeStorageBeforeCreatingSpans(int type, int size, bool hasData)
    {
        Assert.Throws<InvalidDataException>(() => TensorOutputParser.ValidateStorage(type, (nuint)size, hasData));
    }

    [Fact]
    public void RejectsNativeLengthOverflow()
    {
        if (IntPtr.Size < 8)
            return; // This length cannot be represented by a native pointer size on x86.
        var oversized = unchecked((nuint)(((ulong)int.MaxValue + 1) * 4));
        Assert.Throws<InvalidDataException>(() => TensorOutputParser.ValidateStorage(
            TfLiteInterop.kTfLiteFloat32, oversized, true));
    }
}
