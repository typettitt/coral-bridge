using CoralBridge.Processing;
using Xunit;

namespace CoralBridge.Service.Tests;

public class YoloSlimDecoderTests
{
    private readonly sbyte[] scores = new sbyte[YoloSlimDecoder.ScoreBytes];
    private readonly sbyte[] boxes = Enumerable.Repeat((sbyte)-111, YoloSlimDecoder.BoxBytes).ToArray();

    [Fact]
    public void EmptyAndMalformed()
    {
        Assert.Empty(YoloSlimDecoder.Decode(scores, boxes, .45f));
        Assert.Empty(YoloSlimDecoder.Decode(scores, boxes, 1));
        Assert.Throws<ArgumentException>(() => YoloSlimDecoder.Decode([], boxes, .5f));
        Assert.Throws<ArgumentException>(() => YoloSlimDecoder.Decode(scores, [], .5f));
        Assert.Throws<ArgumentOutOfRangeException>(() => YoloSlimDecoder.Decode(scores, boxes, float.NaN));
    }

    [Fact]
    public void ExactThresholdAndClassTies()
    {
        scores[0] = scores[17] = 10;
        var person = Assert.Single(YoloSlimDecoder.Decode(scores, boxes, .5f));
        Assert.Equal("person", YoloSlimDecoder.GetLabel(person.Label));
        Assert.Equal(.5f, person.Score);
        Assert.Empty(YoloSlimDecoder.Decode(scores, boxes, MathF.BitIncrement(.5f)));
    }

    [Fact]
    public void StridesAndLabelMapping()
    {
        scores[0] = 55;
        scores[1600 * 18 + 9] = 90;
        scores[2099 * 18 + 17] = 100;
        var d = YoloSlimDecoder.Decode(scores, boxes, .5f);
        Assert.Equal(new[] { "animal", "bird", "person" }, d.Select(b => YoloSlimDecoder.GetLabel(b.Label)));
        Assert.Equal(.95f, (d[0].X1 + d[0].X2) / 2, 5);
        Assert.Equal(.025f, (d[1].Y1 + d[1].Y2) / 2, 5);
        Assert.Equal(.0125f, (d[2].X1 + d[2].X2) / 2, 5);
    }

    [Fact]
    public void OverlapSuppressionAndCap()
    {
        Array.Fill(boxes, (sbyte)-70);
        scores[1] = 60;
        scores[18] = 61;
        Assert.Equal(0, Assert.Single(YoloSlimDecoder.Decode(scores, boxes, .5f)).Label);
        Array.Fill(scores, (sbyte)55);
        Assert.Equal(20, YoloSlimDecoder.Decode(scores, boxes, .5f).Length);
    }
}
