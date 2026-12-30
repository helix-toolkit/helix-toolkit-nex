namespace HelixToolkit.Nex.Textures;

/// <summary>
/// Encodes pixel data into image files. Register implementations with <see cref="Image.RegisterEncoder"/>.
/// </summary>
/// <remarks>
/// Images can be saved on several threads at the same time, so implementations must be thread-safe.
/// </remarks>
public interface IImageEncoder
{
    /// <summary>The file types this encoder can write.</summary>
    IReadOnlyList<ImageFileType> FileTypes { get; }

    /// <summary>Saves pixel data to a stream.</summary>
    /// <param name="pixelBuffers">Array of pixel buffers to save.</param>
    /// <param name="count">Number of pixel buffers to write.</param>
    /// <param name="description">The image description (dimensions, format, mip levels, etc.).</param>
    /// <param name="stream">The output stream to write to. Encoders must not close it.</param>
    /// <param name="fileType">The file type to write, one of <see cref="FileTypes"/>.</param>
    void Save(
        PixelBuffer[] pixelBuffers,
        int count,
        ImageDescription description,
        Stream stream,
        ImageFileType fileType
    );
}
