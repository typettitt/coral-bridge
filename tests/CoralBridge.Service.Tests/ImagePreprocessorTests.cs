using CoralBridge.Core;
using CoralBridge.Processing;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using Xunit;

namespace CoralBridge.Service.Tests;

public sealed class ImagePreprocessorTests
{
    [Fact]
    public async Task NonSquareRgbHasExactChannelsAndPreservesOriginalDimensions()
    {
        using var image = new Image<Rgb24>(2, 1);
        image[0, 0] = new Rgb24(255, 0, 7);
        image[1, 0] = new Rgb24(3, 128, 250);
        using var stream = new MemoryStream();
        await image.SaveAsPngAsync(stream);
        stream.Position = 0;
        var result = await ImagePreprocessor.PreprocessAsync(stream, 2, 1);
        Assert.Equal(new byte[] { 255, 0, 7, 3, 128, 250 }, result.Data);
        Assert.Equal(2, result.OriginalWidth);
        Assert.Equal(1, result.OriginalHeight);
        Assert.True(stream.CanRead);
    }

    [Fact]
    public async Task ResizeRetainsOriginalGeometryAndExpectedRgbLength()
    {
        using var image = new Image<Rgb24>(3, 2, new Rgb24(5, 6, 7));
        using var stream = new MemoryStream();
        await image.SaveAsPngAsync(stream);
        stream.Position = 0;
        var result = await ImagePreprocessor.PreprocessAsync(stream, 4, 1);
        Assert.Equal(3, result.OriginalWidth);
        Assert.Equal(2, result.OriginalHeight);
        Assert.Equal(Enumerable.Repeat(new byte[] { 5, 6, 7 }, 4).SelectMany(x => x).ToArray(), result.Data);
    }

    [Fact]
    public async Task PixelLimitIsCheckedFromMetadata()
    {
        using var image = new Image<Rgb24>(3, 2);
        using var stream = new MemoryStream();
        await image.SaveAsPngAsync(stream);
        stream.Position = 0;
        await Assert.ThrowsAsync<InvalidDataException>(() => ImagePreprocessor.PreprocessAsync(stream, 2, 2,
            new ServiceOptions { MaxImagePixels = 5 }));
    }

    [Fact]
    public async Task CancelledDecodeStopsBeforePreprocessing()
    {
        using var image = new Image<Rgb24>(2, 2);
        using var stream = new MemoryStream();
        await image.SaveAsPngAsync(stream);
        stream.Position = 0;
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ImagePreprocessor.PreprocessAsync(stream, 2, 2, cancellationToken: cancelled.Token));
    }
}
