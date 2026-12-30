namespace HelixToolkit.Nex.Textures;

/// <summary>
/// The registered image decoders and encoders. All members are thread-safe.
/// </summary>
internal sealed class ImageCodecRegistry
{
    private readonly Lock _lock = new();

    // The last registered codec comes first. The arrays are replaced as a whole, never modified, so that
    // images can be loaded and saved during a registration.
    private volatile IImageDecoder[] _decoders = [];
    private volatile IImageEncoder[] _encoders = [];

    /// <summary>Adds a decoder before all others, or does nothing if it is already registered.</summary>
    public void RegisterDecoder(IImageDecoder decoder)
    {
        ArgumentNullException.ThrowIfNull(decoder);
        lock (_lock)
        {
            _decoders = Add(_decoders, decoder);
        }
    }

    /// <summary>Removes a decoder. Returns <c>false</c> if it is not registered.</summary>
    public bool UnregisterDecoder(IImageDecoder decoder)
    {
        ArgumentNullException.ThrowIfNull(decoder);
        lock (_lock)
        {
            var count = _decoders.Length;
            _decoders = Remove(_decoders, decoder);
            return _decoders.Length < count;
        }
    }

    /// <summary>Checks if a decoder with the given full type name is registered.</summary>
    public bool HasDecoder(string typeName) => _decoders.Any(d => d.GetType().FullName == typeName);

    /// <summary>Adds an encoder before all others, or does nothing if it is already registered.</summary>
    public void RegisterEncoder(IImageEncoder encoder)
    {
        ArgumentNullException.ThrowIfNull(encoder);
        if (encoder.FileTypes.Count == 0)
        {
            throw new ArgumentException("The encoder has no file types", nameof(encoder));
        }
        lock (_lock)
        {
            _encoders = Add(_encoders, encoder);
        }
    }

    /// <summary>Removes an encoder. Returns <c>false</c> if it is not registered.</summary>
    public bool UnregisterEncoder(IImageEncoder encoder)
    {
        ArgumentNullException.ThrowIfNull(encoder);
        lock (_lock)
        {
            var count = _encoders.Length;
            _encoders = Remove(_encoders, encoder);
            return _encoders.Length < count;
        }
    }

    /// <summary>Returns the first image a decoder can load, or <c>null</c> if there is none.</summary>
    public Image? Load(IntPtr dataPointer, int dataSize, bool makeACopy)
    {
        foreach (var decoder in _decoders)
        {
            if (decoder.Decode(dataPointer, dataSize, makeACopy) is { } image)
            {
                return image;
            }
        }
        return null;
    }

    /// <summary>Returns the encoder registered last for the file type.</summary>
    /// <exception cref="NotSupportedException">No encoder is registered for the file type.</exception>
    public IImageEncoder GetEncoder(ImageFileType fileType)
    {
        ArgumentNullException.ThrowIfNull(fileType);
        foreach (var encoder in _encoders)
        {
            if (encoder.FileTypes.Contains(fileType))
            {
                return encoder;
            }
        }
        // SkiaSharp cannot save GIF files
        var hint = fileType == ImageFileType.Gif ? null : CodecPackages.GetHint(fileType);
        throw new NotSupportedException($"No encoder registered for file type {fileType}. {hint}".TrimEnd());
    }

    private static T[] Add<T>(T[] codecs, T codec)
        where T : class => codecs.Contains(codec) ? codecs : [codec, .. codecs];

    private static T[] Remove<T>(T[] codecs, T codec)
        where T : class => [.. codecs.Where(c => !c.Equals(codec))];
}
