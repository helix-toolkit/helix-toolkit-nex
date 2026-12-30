namespace HelixToolkit.Nex.Textures;

/// <summary>
/// Tells which package loads and saves a file type that this package does not support itself.
/// </summary>
internal static class CodecPackages
{
    /// <summary>
    /// Returns the file type of data that needs a codec package, or <c>null</c> for other data.
    /// </summary>
    public static ImageFileType? Detect(ReadOnlySpan<byte> data) =>
        data switch
        {
            [0x89, (byte)'P', (byte)'N', (byte)'G', ..] => ImageFileType.Png,
            [0xFF, 0xD8, 0xFF, ..] => ImageFileType.Jpg,
            [(byte)'G', (byte)'I', (byte)'F', (byte)'8', ..] => ImageFileType.Gif,
            [(byte)'B', (byte)'M', ..] => ImageFileType.Bmp,
            [(byte)'R', (byte)'I', (byte)'F', (byte)'F', _, _, _, _, (byte)'W', (byte)'E', (byte)'B', (byte)'P', ..] =>
                ImageFileType.Webp,
            [(byte)'I', (byte)'I', 42 or 43, 0, ..] or [(byte)'M', (byte)'M', 0, 42 or 43, ..] => ImageFileType.Tiff,
            _ => null,
        };

    /// <summary>
    /// Describes what a file type needs, or returns <c>null</c> if no package supports it.
    /// </summary>
    public static string? GetHint(ImageFileType fileType)
    {
        if (fileType == ImageFileType.Tiff)
        {
            return Hint("TiffCodec", "Tiff");
        }
        return
            fileType == ImageFileType.Png
            || fileType == ImageFileType.Jpg
            || fileType == ImageFileType.Webp
            || fileType == ImageFileType.Gif
            || fileType == ImageFileType.Bmp
            ? Hint("SkiaSharpCodec", "SkiaSharp")
            : null;

        string Hint(string codec, string package) =>
            $"{fileType} images need the HelixToolkit.Nex.Textures.{package} package and a call to {codec}.Register() at startup.";
    }

    /// <summary>Describes why no decoder could load the data.</summary>
    public static string GetLoadError(ReadOnlySpan<byte> data, ImageCodecRegistry registry)
    {
        if (Detect(data) is not { } fileType)
        {
            return "No registered decoder could load the data.";
        }
        var reason = registry.HasDecoder(GetCodecTypeName(fileType))
            ? "The image is damaged, or larger than Image.MaxDecodedSizeInBytes."
            : GetHint(fileType);
        return $"No registered decoder could load this {fileType} image. {reason}";
    }

    // The codec packages depend on this package, so their types can only be compared by name
    private static string GetCodecTypeName(ImageFileType fileType) =>
        fileType == ImageFileType.Tiff
            ? "HelixToolkit.Nex.Textures.TiffCodec"
            : "HelixToolkit.Nex.Textures.SkiaSharpCodec";
}
