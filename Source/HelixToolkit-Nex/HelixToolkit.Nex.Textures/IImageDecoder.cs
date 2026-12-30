namespace HelixToolkit.Nex.Textures;

/// <summary>
/// Decodes image files into <see cref="Image"/> objects. Register implementations with
/// <see cref="Image.RegisterDecoder"/>.
/// </summary>
/// <remarks>
/// Images can be loaded on several threads at the same time, so implementations must be thread-safe.
/// </remarks>
public interface IImageDecoder
{
    /// <summary>
    /// Decodes an image. Returns <c>null</c> if this decoder does not recognize the data, so that the
    /// next decoder is tried. An exception ends loading without trying other decoders.
    /// </summary>
    /// <param name="dataPointer">Pointer to the encoded image. Decoders must never free it.</param>
    /// <param name="dataSize">Size of the data in bytes.</param>
    /// <param name="makeACopy">
    /// If true, the returned image must not use the data, because it can become invalid as soon as this
    /// method returns. If false, the image may use the data directly.
    /// </param>
    /// <returns>A decoded <see cref="Image"/>, or <c>null</c> if the data is not recognized.</returns>
    /// <remarks>
    /// Files can declare huge dimensions. Check them with <see cref="Image.IsDecodableSize"/> and the
    /// size of a decoded pixel before allocating the pixels.
    /// </remarks>
    Image? Decode(IntPtr dataPointer, int dataSize, bool makeACopy);
}
