using System.Runtime.InteropServices;
using HelixToolkit.Nex.Graphics;
using Microsoft.Extensions.Logging;
using SkiaSharp;

namespace HelixToolkit.Nex.Textures;

/// <summary>
/// Image codec backed by SkiaSharp. Call <see cref="Register"/> at startup to use it.
/// Supports both decode and encode for PNG, JPG, and WebP formats. Supports decode only for BMP and GIF.
/// </summary>
/// <remarks>
/// <para>All images are decoded to <see cref="Format.RGBA_UN8"/> (Rgba32) for maximum compatibility.</para>
/// <para>
/// Encoding supports all pixel formats that have a matching value in <see cref="SKColorType"/>.
/// </para>
/// </remarks>
public sealed class SkiaSharpCodec : IImageDecoder, IImageEncoder
{
    /// <summary>
    /// Shared singleton instance. Use <see cref="Register"/> to register it.
    /// </summary>
    public static readonly SkiaSharpCodec Instance = new();

    private static readonly Dictionary<ImageFileType, SKEncodedImageFormat> _encodedFormats = new()
    {
        [ImageFileType.Png] = SKEncodedImageFormat.Png,
        [ImageFileType.Jpg] = SKEncodedImageFormat.Jpeg,
        [ImageFileType.Webp] = SKEncodedImageFormat.Webp,
    };

    // Created on use, because codecs are registered before most apps set LogManager.Factory
    private static ILogger Logger => LogManager.Create<SkiaSharpCodec>();

    private SkiaSharpCodec() { }

    /// <summary>
    /// Registers this codec for loading and saving images. Call it once at startup, before the first
    /// image is loaded. Calling it again has no effect.
    /// </summary>
    public static void Register()
    {
        Image.RegisterDecoder(Instance);
        Image.RegisterEncoder(Instance);
    }

    /// <inheritdoc/>
    public IReadOnlyList<ImageFileType> FileTypes { get; } =
        [ImageFileType.Png, ImageFileType.Jpg, ImageFileType.Webp];

    /// <inheritdoc/>
    public unsafe Image? Decode(IntPtr dataPointer, int dataSize, bool makeACopy)
    {
        if (dataPointer == IntPtr.Zero || dataSize <= 0)
        {
            return null;
        }

        using var stream = new UnmanagedMemoryStream((byte*)dataPointer, dataSize);
        using var codec = SKCodec.Create(stream, out var result);

        if (codec is null || result != SKCodecResult.Success)
        {
            // Not a format SkiaSharp recognizes
            return null;
        }

        if (!Image.IsDecodableSize(codec.Info.Width, codec.Info.Height))
        {
            Logger.LogWarning(
                "Rejected an image of {WIDTH}x{HEIGHT} pixels: invalid, or larger than Image.MaxDecodedSizeInBytes.",
                codec.Info.Width,
                codec.Info.Height
            );
            return null;
        }

        var info = new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        using var bitmap = SKBitmap.Decode(codec, info);

        if (bitmap is null)
        {
            return null;
        }

        return ConvertToImage(bitmap);
    }

    /// <inheritdoc/>
    public void Save(
        PixelBuffer[] pixelBuffers,
        int count,
        ImageDescription description,
        Stream stream,
        ImageFileType fileType
    )
    {
        ArgumentNullException.ThrowIfNull(pixelBuffers);
        ArgumentNullException.ThrowIfNull(stream);

        if (count == 0 || pixelBuffers.Length == 0)
        {
            throw new ArgumentException("No pixel buffers to save");
        }

        if (!_encodedFormats.TryGetValue(fileType, out var encodedFormat))
        {
            throw new NotSupportedException($"SkiaSharp cannot save file type {fileType}");
        }

        // Save mip0 of the first array slice
        var pb = pixelBuffers[0];
        using var bitmap = ConvertToSKBitmap(pb);

        // Fails for example if the image is larger than the file type allows
        if (!bitmap.Encode(stream, encodedFormat, 100))
        {
            throw new InvalidOperationException(
                $"SkiaSharp failed to save an image of {pb.Width}x{pb.Height} pixels as {fileType}"
            );
        }
    }

    // -------------------------------------------------------------------------
    // Private helpers
    // -------------------------------------------------------------------------

    /// <summary>
    /// Converts a SkiaSharp <see cref="SKBitmap"/> to a Nex <see cref="Image"/> with <see cref="Format.RGBA_UN8"/>.
    /// The bitmap must be decoded with <see cref="SKColorType.Rgba8888"/> and <see cref="SKAlphaType.Unpremul"/>.
    /// </summary>
    private static unsafe Image ConvertToImage(SKBitmap bitmap)
    {
        HxDebug.Assert(bitmap.ColorType == SKColorType.Rgba8888);
        HxDebug.Assert(bitmap.AlphaType == SKAlphaType.Unpremul);

        var image = Image.New2D(bitmap.Width, bitmap.Height, 1, Format.RGBA_UN8);
        var pb = image.GetPixelBuffer(0, 0);

        var srcSpan = bitmap.GetPixelSpan();
        var dstSpan = new Span<byte>((byte*)pb.DataPointer, pb.RowStride * pb.Height);

        HxDebug.Assert(srcSpan.Length == dstSpan.Length);

        srcSpan.CopyTo(dstSpan);

        return image;
    }

    /// <summary>
    /// Builds a SkiaSharp <see cref="SKBitmap"/> from a <see cref="PixelBuffer"/>.
    /// </summary>
    private static SKBitmap ConvertToSKBitmap(PixelBuffer pb)
    {
        var colorType = pb.Format switch
        {
            Format.R_UN8 => SKColorType.Gray8,
            Format.RG_UN8 => SKColorType.Rg88,
            Format.RG_F16 => SKColorType.RgF16,
            Format.RGBA_UN8 => SKColorType.Rgba8888,
            Format.RGBA_F16 => SKColorType.RgbaF16,
            Format.RGBA_F32 => SKColorType.RgbaF32,
            Format.RGBA_SRGB8 => SKColorType.Rgba8888,
            Format.BGRA_UN8 => SKColorType.Bgra8888,
            Format.BGRA_SRGB8 => SKColorType.Bgra8888,
            _ => throw new ArgumentException("Unsupported format"),
        };

        var buffer = pb.GetPixels<byte>();
        var handle = GCHandle.Alloc(buffer, GCHandleType.Pinned);

        var info = new SKImageInfo(pb.Width, pb.Height, colorType, SKAlphaType.Unpremul);
        var bitmap = new SKBitmap();

        try
        {
            bitmap.InstallPixels(
                info,
                handle.AddrOfPinnedObject(),
                pb.Width * pb.PixelSize,
                delegate
                {
                    handle.Free();
                }
            );
        }
        catch
        {
            handle.Free();
            throw;
        }

        // Skia's encoders for various file formats do not all support the same color types.
        // Convert to a color type that every encoder supports first if needed.
        if (colorType is not SKColorType.Rgba8888 and not SKColorType.Bgra8888)
        {
            var converted = ConvertToRgba8888(bitmap);
            bitmap.Dispose();
            bitmap = converted;
        }

        return bitmap;
    }

    private static SKBitmap ConvertToRgba8888(SKBitmap bitmap)
    {
        var converted = new SKBitmap(bitmap.Width, bitmap.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        using var canvas = new SKCanvas(converted);
        using var paint = new SKPaint { BlendMode = SKBlendMode.Src };

        canvas.DrawBitmap(bitmap, 0, 0, SKSamplingOptions.Default, paint);

        return converted;
    }
}
