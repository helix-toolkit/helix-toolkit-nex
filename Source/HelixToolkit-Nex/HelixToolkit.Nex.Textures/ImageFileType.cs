namespace HelixToolkit.Nex.Textures;

/// <summary>
/// Identifies an image file format. Define additional values for custom formats and register an
/// <see cref="IImageEncoder"/> for them with <see cref="Image.RegisterEncoder"/>.
/// </summary>
/// <example>
/// <code>public static readonly ImageFileType Qoi = new("Qoi");</code>
/// </example>
public sealed record ImageFileType
{
    public static readonly ImageFileType Dds = new("Dds");
    public static readonly ImageFileType Png = new("Png");
    public static readonly ImageFileType Gif = new("Gif");
    public static readonly ImageFileType Jpg = new("Jpg");
    public static readonly ImageFileType Bmp = new("Bmp");
    public static readonly ImageFileType Tiff = new("Tiff");
    public static readonly ImageFileType Webp = new("Webp");
    public static readonly ImageFileType Tga = new("Tga");

    /// <param name="id">The unique, case-sensitive name of the format.</param>
    public ImageFileType(string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        Id = id;
    }

    /// <summary>The unique, case-sensitive name of the format. Values with the same ID are equal.</summary>
    public string Id { get; }

    /// <inheritdoc/>
    public override string ToString() => Id;
}
