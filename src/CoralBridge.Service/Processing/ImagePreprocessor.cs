using CoralBridge.Core;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;

namespace CoralBridge.Processing;

/// <summary>
/// Handles bounded image preprocessing for the configured RGB detector model.
/// </summary>
public static class ImagePreprocessor
{
    /// <summary>
    /// Result of image preprocessing
    /// </summary>
    public readonly record struct PreprocessedImage(
        byte[] Data,
        int OriginalWidth,
        int OriginalHeight);

    /// <summary>
    /// Preprocesses an image for object detection.
    /// Resizes to the target dimensions and converts to RGB byte array.
    /// </summary>
    /// <param name="imageStream">Stream containing the image data</param>
    /// <param name="targetWidth">Model input width</param>
    /// <param name="targetHeight">Model input height</param>
    /// <returns>Preprocessed image data in NHWC format</returns>
    public static async Task<PreprocessedImage> PreprocessAsync(
        Stream imageStream,
        int targetWidth,
        int targetHeight,
        ServiceOptions? limits = null,
        CancellationToken cancellationToken = default)
    {
        limits ??= new ServiceOptions();
        if (!imageStream.CanSeek) throw new InvalidDataException("Image input must be seekable.");
        if (imageStream.Length > limits.MaxImageBytes) throw new InvalidDataException("Image exceeds the byte limit.");
        var origin = imageStream.Position;
        var decoderOptions = new DecoderOptions { SkipMetadata = true, MaxFrames = 1 };
        var info = await Image.IdentifyAsync(decoderOptions, imageStream, cancellationToken);
        ValidateDimensions(info.Width, info.Height, limits);
        imageStream.Position = origin;
        using var image = await Image.LoadAsync<Rgb24>(decoderOptions, imageStream, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        return Preprocess(image, targetWidth, targetHeight);
    }

    /// <summary>
    /// Preprocesses an image from a byte array.
    /// </summary>
    public static PreprocessedImage Preprocess(
        ReadOnlySpan<byte> imageBytes,
        int targetWidth,
        int targetHeight)
    {
        var limits = new ServiceOptions();
        if (imageBytes.Length > limits.MaxImageBytes) throw new InvalidDataException("Image exceeds the byte limit.");
        var decoderOptions = new DecoderOptions { SkipMetadata = true, MaxFrames = 1 };
        var info = Image.Identify(decoderOptions, imageBytes);
        ValidateDimensions(info.Width, info.Height, limits);
        using var image = Image.Load<Rgb24>(decoderOptions, imageBytes);
        return Preprocess(image, targetWidth, targetHeight);
    }

    /// <summary>
    /// Preprocesses an already-loaded image.
    /// </summary>
    public static PreprocessedImage Preprocess(
        Image<Rgb24> image,
        int targetWidth,
        int targetHeight)
    {
        ValidateDimensions(image.Width, image.Height, new ServiceOptions());
        ValidateDimensions(targetWidth, targetHeight, new ServiceOptions());
        var originalWidth = image.Width;
        var originalHeight = image.Height;

        // Resize the image to target dimensions
        if (image.Width != targetWidth || image.Height != targetHeight)
        {
            image.Mutate(x => x.Resize(targetWidth, targetHeight));
        }

        // Convert to RGB byte array in NHWC format [1, H, W, 3]
        var data = new byte[checked(targetWidth * targetHeight * 3)];

        image.ProcessPixelRows(accessor =>
        {
            for (var y = 0; y < accessor.Height; y++)
            {
                var row = accessor.GetRowSpan(y);
                var baseIndex = y * targetWidth * 3;

                for (var x = 0; x < row.Length; x++)
                {
                    var pixel = row[x];
                    var index = baseIndex + x * 3;

                    data[index] = pixel.R;
                    data[index + 1] = pixel.G;
                    data[index + 2] = pixel.B;
                }
            }
        });

        return new PreprocessedImage(data, originalWidth, originalHeight);
    }

    private static void ValidateDimensions(int width, int height, ServiceOptions limits)
    {
        if (width <= 0 || height <= 0 || width > limits.MaxImageDimension ||
            height > limits.MaxImageDimension || (long)width * height > limits.MaxImagePixels)
            throw new InvalidDataException("Image dimensions exceed configured limits.");
    }

}
