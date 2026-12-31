using System.Runtime.InteropServices;
using HelixToolkit.Nex.Graphics;
using Microsoft.Extensions.Logging;

namespace HelixToolkit.Nex.Textures;

/// <summary>
/// CPU-side container for pixel data. Manages an unmanaged memory buffer holding all pixel data
/// contiguously across array slices, mip levels, and z-slices.
/// </summary>
public sealed class Image : IDisposable
{
    // ---- Internal pixel buffer array ----

    /// <summary>
    /// All pixel buffers, indexed by (arraySlice * zBufferCountPerArraySlice + mipZOffset + zSlice).
    /// </summary>
    internal PixelBuffer[] PixelBuffers = [];

    /// <summary>
    /// Maps mip level index → starting z-buffer index within one array slice.
    /// Has MipLevels+1 entries; the last entry equals zBufferCountPerArraySlice.
    /// </summary>
    private List<int> _mipMapToZIndex = [];

    /// <summary>
    /// Total number of z-buffers (across all mip levels) per array slice.
    /// </summary>
    private int _zBufferCountPerArraySlice;

    private MipMapDescription[] _mipmapDescriptions = [];

    // ---- Codec registry ----

    // Created on use, because codecs are registered before most apps set LogManager.Factory
    private static ILogger Logger => LogManager.Create<Image>();

    private static readonly ImageCodecRegistry _registry = new();

    static Image()
    {
        // The last registered decoder is tried first. TGA files have no signature, so the TGA decoder
        // can accept the data of other formats and must be tried last.
        RegisterDecoder(TgaDecoder.Instance);
        RegisterDecoder(DDSCodec.Instance);

        RegisterEncoder(DDSCodec.Instance);
        RegisterEncoder(BmpEncoder.Instance);
        RegisterEncoder(TgaDecoder.Instance);
    }

    // ---- Buffer ownership fields ----

    private int _totalSizeInBytes;
    private IntPtr _buffer;
    private bool _bufferIsDisposable;
    private GCHandle? _handle;
    private bool _disposed;

    // ---- Public properties ----

    public ImageDescription Description { get; private set; }
    public int TotalSizeInBytes => _totalSizeInBytes;

    /// <summary>
    /// The first pixel of the image, or <see cref="IntPtr.Zero"/> after the image was disposed. The
    /// data of all array slices follows, each with all of its mip levels.
    /// </summary>
    public IntPtr DataPointer => _buffer == IntPtr.Zero ? IntPtr.Zero : PixelBuffers[0].DataPointer;

    /// <summary>
    /// The largest decoded size, in bytes, the TGA, TIFF and SkiaSharp decoders accept. Larger images
    /// are rejected before their pixels are allocated, because a tiny compressed file can declare huge
    /// dimensions. Defaults to 1 GiB (16384 x 16384 RGBA8).
    /// </summary>
    /// <remarks>
    /// DDS images are not affected: they are uncompressed containers, so their size is limited by the
    /// size of the file. No image can be larger than <see cref="int.MaxValue"/> bytes.
    /// </remarks>
    public static long MaxDecodedSizeInBytes { get; set; } = 1L << 30;

    /// <summary>
    /// Checks that a decoded image has valid dimensions and respects <see cref="MaxDecodedSizeInBytes"/>.
    /// Decoders call this before they allocate the pixels.
    /// </summary>
    /// <param name="width">Width in pixels.</param>
    /// <param name="height">Height in pixels.</param>
    /// <param name="bytesPerPixel">Size of a decoded pixel, for example 16 for RGBA_F32.</param>
    public static bool IsDecodableSize(int width, int height, int bytesPerPixel = 4)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bytesPerPixel);
        return width > 0
            && height > 0
            && (long)width * height <= Math.Min(MaxDecodedSizeInBytes, int.MaxValue) / bytesPerPixel;
    }

    // ---- Constructors ----

    private Image() { }

    internal Image(
        ImageDescription description,
        IntPtr dataPointer,
        int offset,
        PitchFlags pitchFlags = PitchFlags.None
    )
    {
        Initialize(description, dataPointer, offset, pitchFlags);
    }

    // ---- IDisposable ----

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        if (_handle.HasValue)
            _handle.Value.Free();

        if (_bufferIsDisposable && _buffer != IntPtr.Zero)
            Marshal.FreeHGlobal(_buffer);
        _buffer = IntPtr.Zero;

        GC.SuppressFinalize(this);
    }

    // ---- Pixel buffer access ----

    /// <summary>
    /// Gets the mipmap description for the specified mip level.
    /// </summary>
    public MipMapDescription GetMipMapDescription(int mipmap) => _mipmapDescriptions[mipmap];

    /// <summary>
    /// Gets the pixel buffer for the specified array/z-slice index and mip level.
    /// For Texture3D, <paramref name="arrayOrZSliceIndex"/> is the z-slice index.
    /// For other dimensions, it is the array slice index.
    /// </summary>
    public PixelBuffer GetPixelBuffer(int arrayOrZSliceIndex, int mipmap)
    {
        if (mipmap >= Description.MipLevels)
            throw new ArgumentException("Invalid mipmap level", nameof(mipmap));

        if (Description.Dimension == TextureDimension.Texture3D)
        {
            if (arrayOrZSliceIndex >= Description.Depth)
                throw new ArgumentException("Invalid z slice index", nameof(arrayOrZSliceIndex));
            return GetPixelBufferUnsafe(0, arrayOrZSliceIndex, mipmap);
        }

        if (arrayOrZSliceIndex >= Description.ArraySize)
            throw new ArgumentException("Invalid array slice index", nameof(arrayOrZSliceIndex));
        return GetPixelBufferUnsafe(arrayOrZSliceIndex, 0, mipmap);
    }

    /// <summary>
    /// Gets the pixel buffer for the specified array index, z-slice index, and mip level.
    /// </summary>
    public PixelBuffer GetPixelBuffer(int arrayIndex, int zIndex, int mipmap)
    {
        if (mipmap >= Description.MipLevels)
            throw new ArgumentException("Invalid mipmap level", nameof(mipmap));
        if (arrayIndex >= Description.ArraySize)
            throw new ArgumentException("Invalid array slice index", nameof(arrayIndex));
        if (zIndex >= Description.Depth)
            throw new ArgumentException("Invalid z slice index", nameof(zIndex));
        return GetPixelBufferUnsafe(arrayIndex, zIndex, mipmap);
    }

    private PixelBuffer GetPixelBufferUnsafe(int arrayIndex, int zIndex, int mipmap)
    {
        var depthIndex = _mipMapToZIndex[mipmap];
        var pixelBufferIndex = arrayIndex * _zBufferCountPerArraySlice + depthIndex + zIndex;
        return PixelBuffers[pixelBufferIndex];
    }

    // ---- Factory methods ----

    /// <summary>Creates a new Image from an <see cref="ImageDescription"/>, allocating a new buffer.</summary>
    public static Image New(ImageDescription description) => New(description, IntPtr.Zero);

    /// <summary>Creates a new Image from an <see cref="ImageDescription"/> using an existing data pointer.</summary>
    public static Image New(ImageDescription description, IntPtr dataPointer) =>
        new Image(description, dataPointer, 0);

    /// <summary>Creates a new 2D image.</summary>
    public static Image New2D(
        int width,
        int height,
        MipMapCount mipMapCount,
        Format format,
        int arraySize = 1
    ) => New2D(width, height, mipMapCount, format, arraySize, IntPtr.Zero);

    /// <summary>Creates a new 2D image using an existing data pointer.</summary>
    public static Image New2D(
        int width,
        int height,
        MipMapCount mipMapCount,
        Format format,
        int arraySize,
        IntPtr dataPointer
    ) =>
        new(
            CreateDescription(
                TextureDimension.Texture2D,
                width,
                height,
                1,
                mipMapCount,
                format,
                arraySize
            ),
            dataPointer,
            0
        );

    /// <summary>Creates a new cube image (arraySize = 6).</summary>
    public static Image NewCube(int width, MipMapCount mipMapCount, Format format) =>
        NewCube(width, mipMapCount, format, IntPtr.Zero);

    /// <summary>Creates a new cube image using an existing data pointer.</summary>
    public static Image NewCube(
        int width,
        MipMapCount mipMapCount,
        Format format,
        IntPtr dataPointer
    ) =>
        new(
            CreateDescription(
                TextureDimension.TextureCube,
                width,
                width,
                1,
                mipMapCount,
                format,
                6
            ),
            dataPointer,
            0
        );

    /// <summary>
    /// Creates a cube image (arraySize = 6) by assembling six individual face images.
    /// <para>
    /// Faces must be supplied in the standard cubemap layer order expected by the graphics
    /// backend: index 0 = +X, 1 = -X, 2 = +Y, 3 = -Y, 4 = +Z, 5 = -Z. All faces must be
    /// square, share the same width/height and the same <see cref="Format"/>. Only mip level 0
    /// of each face is copied; the returned cube has a single mip level, so request mipmap
    /// generation at upload time (e.g. <c>generateMipmaps: true</c>) if you need a mip chain.
    /// </para>
    /// </summary>
    /// <param name="faces">Exactly six face images in +X, -X, +Y, -Y, +Z, -Z order.</param>
    /// <returns>A newly allocated cube <see cref="Image"/> that owns its pixel buffer.</returns>
    /// <exception cref="ArgumentException">
    /// Thrown when there are not exactly six faces, a face is null, a face is not square, or the
    /// faces differ in size or format.
    /// </exception>
    public static Image NewCube(IReadOnlyList<Image> faces)
    {
        ArgumentNullException.ThrowIfNull(faces);
        if (faces.Count != 6)
        {
            throw new ArgumentException(
                $"A cubemap requires exactly 6 faces, but {faces.Count} were provided.",
                nameof(faces)
            );
        }

        var first = faces[0] ?? throw new ArgumentException("Cube face 0 is null.", nameof(faces));
        var width = first.Description.Width;
        var format = first.Description.Format;

        for (var i = 0; i < 6; ++i)
        {
            var face = faces[i] ?? throw new ArgumentException(
                $"Cube face {i} is null.",
                nameof(faces)
            );
            var desc = face.Description;
            if (desc.Width <= 0 || desc.Width != desc.Height)
            {
                throw new ArgumentException(
                    $"Cube face {i} must be square, but is {desc.Width}x{desc.Height}.",
                    nameof(faces)
                );
            }
            if (desc.Width != width)
            {
                throw new ArgumentException(
                    $"Cube face {i} is {desc.Width}x{desc.Height}, expected {width}x{width} to match face 0.",
                    nameof(faces)
                );
            }
            if (desc.Format != format)
            {
                throw new ArgumentException(
                    $"Cube face {i} has format {desc.Format}, expected {format} to match face 0.",
                    nameof(faces)
                );
            }
        }

        var cube = NewCube(width, 1, format);
        for (var i = 0; i < 6; ++i)
        {
            // Copy each face's base mip into the matching cube array slice (face layer).
            faces[i].GetPixelBuffer(0, 0).CopyTo(cube.GetPixelBuffer(i, 0));
        }
        return cube;
    }

    /// <summary>Creates a new 3D image.</summary>
    public static Image New3D(
        int width,
        int height,
        int depth,
        MipMapCount mipMapCount,
        Format format
    ) => New3D(width, height, depth, mipMapCount, format, IntPtr.Zero);

    /// <summary>Creates a new 3D image using an existing data pointer.</summary>
    public static Image New3D(
        int width,
        int height,
        int depth,
        MipMapCount mipMapCount,
        Format format,
        IntPtr dataPointer
    ) =>
        new(
            CreateDescription(
                TextureDimension.Texture3D,
                width,
                height,
                depth,
                mipMapCount,
                format,
                1
            ),
            dataPointer,
            0
        );

    private static ImageDescription CreateDescription(
        TextureDimension dimension,
        int width,
        int height,
        int depth,
        MipMapCount mipMapCount,
        Format format,
        int arraySize
    ) =>
        new()
        {
            Dimension = dimension,
            Width = width,
            Height = height,
            Depth = depth,
            ArraySize = arraySize,
            Format = format,
            MipLevels = mipMapCount,
        };

    // ---- Codec registration ----

    /// <summary>
    /// Registers a decoder. It is tried before all decoders registered earlier, including the built-in
    /// ones, so it can also replace the decoder of a built-in format.
    /// </summary>
    /// <remarks>
    /// Registering a decoder again has no effect and does not change the order. This method is thread-safe.
    /// </remarks>
    public static void RegisterDecoder(IImageDecoder decoder) => _registry.RegisterDecoder(decoder);

    /// <summary>Removes a decoder. This method is thread-safe.</summary>
    /// <returns><c>false</c> if the decoder is not registered.</returns>
    public static bool UnregisterDecoder(IImageDecoder decoder) => _registry.UnregisterDecoder(decoder);

    /// <summary>
    /// Registers an encoder for all of its <see cref="IImageEncoder.FileTypes"/>. It is used instead of the
    /// encoders registered earlier for these types, including the built-in ones.
    /// </summary>
    /// <remarks>
    /// Registering an encoder again has no effect and does not change the order. This method is thread-safe.
    /// </remarks>
    /// <exception cref="ArgumentException">The encoder has no file types.</exception>
    public static void RegisterEncoder(IImageEncoder encoder) => _registry.RegisterEncoder(encoder);

    /// <summary>
    /// Removes an encoder. The encoders registered earlier for its file types are used again. This method
    /// is thread-safe.
    /// </summary>
    /// <returns><c>false</c> if the encoder is not registered.</returns>
    public static bool UnregisterEncoder(IImageEncoder encoder) => _registry.UnregisterEncoder(encoder);

    // ---- Loading ----

    // Load returns null if there is no decoder. A null result is easy to miss, so if the data needs a codec
    // package, a warning tells which one. LoadOrThrow has the same text in its exception.

    /// <summary>Loads an image from a managed byte array.</summary>
    /// <returns>
    /// The image, or <c>null</c> if no registered decoder can load the data. This package itself only loads
    /// DDS and TGA files. Other formats need a codec package, or a decoder registered with
    /// <see cref="RegisterDecoder"/>.
    /// </returns>
    public static Image? Load(byte[] buffer) => WarnIfNull(LoadCore(buffer), buffer);

    /// <summary>Loads an image from a stream.</summary>
    /// <inheritdoc cref="Load(byte[])" path="/returns"/>
    public static Image? Load(Stream imageStream) => Load(ReadToEnd(imageStream));

    /// <summary>Loads an image from a file.</summary>
    /// <inheritdoc cref="Load(byte[])" path="/returns"/>
    public static Image? Load(string fileName) => Load(File.ReadAllBytes(fileName));

    /// <summary>Loads an image from a stream, or throws if no registered decoder can load the data.</summary>
    /// <exception cref="InvalidOperationException">
    /// The data cannot be loaded. If its format needs a codec package, the message names it.
    /// </exception>
    public static Image LoadOrThrow(Stream imageStream)
    {
        var data = ReadToEnd(imageStream);
        return LoadCore(data)
            ?? throw new InvalidOperationException(
                $"Failed to load image from stream. {CodecPackages.GetLoadError(data, _registry)}"
            );
    }

    /// <summary>Loads an image from a file, or throws if no registered decoder can load the data.</summary>
    /// <exception cref="InvalidOperationException">
    /// The data cannot be loaded. If its format needs a codec package, the message names it.
    /// </exception>
    public static Image LoadOrThrow(string fileName)
    {
        var data = File.ReadAllBytes(fileName);
        return LoadCore(data)
            ?? throw new InvalidOperationException(
                $"Failed to load image from file '{fileName}'. {CodecPackages.GetLoadError(data, _registry)}"
            );
    }

    private static Image? WarnIfNull(Image? image, ReadOnlySpan<byte> data)
    {
        if (image is null && CodecPackages.Detect(data) is not null)
        {
            Logger.LogWarning("{MESSAGE}", CodecPackages.GetLoadError(data, _registry));
        }
        return image;
    }

    private static Image? LoadCore(byte[] buffer)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        var size = buffer.Length;

        // Pin large arrays on the LOH instead of copying
        if (size > (85 * 1024))
        {
            var handle = GCHandle.Alloc(buffer, GCHandleType.Pinned);
            var imageOwnsHandle = false;
            try
            {
                var data = handle.AddrOfPinnedObject();
                var image = _registry.Load(data, size, false);
                if (image is not null && image._buffer >= data && image._buffer < data + size)
                {
                    // The image uses the array directly, so it must stay pinned until the image is disposed
                    image._handle = handle;
                    imageOwnsHandle = true;
                }
                return image;
            }
            finally
            {
                // Most decoders copy the pixels, and unknown or invalid data yields no image. The image can
                // also own the handle of another array, if its decoder unpacked the data and loaded that.
                if (!imageOwnsHandle)
                {
                    handle.Free();
                }
            }
        }

        unsafe
        {
            fixed (void* pbuffer = buffer)
                return _registry.Load((IntPtr)pbuffer, size, true);
        }
    }

    private static byte[] ReadToEnd(Stream imageStream)
    {
        ArgumentNullException.ThrowIfNull(imageStream);

        // Read into an array of the right size if possible, instead of growing and copying one
        if (imageStream.CanSeek)
        {
            var remaining = imageStream.Length - imageStream.Position;
            if (remaining > 0 && remaining <= Array.MaxLength)
            {
                var data = new byte[remaining];
                var read = imageStream.ReadAtLeast(data, data.Length, throwOnEndOfStream: false);
                return read == data.Length ? data : data[..read];
            }
        }

        using var ms = new MemoryStream();
        imageStream.CopyTo(ms);
        return ms.ToArray();
    }

    /// <summary>Loads an image from an unmanaged memory pointer.</summary>
    /// <param name="dataPointer">
    /// The encoded image. The caller keeps ownership: neither this method nor the returned image frees
    /// it, whether loading succeeds or not.
    /// </param>
    /// <param name="dataSize">Size of the data in bytes.</param>
    /// <param name="makeACopy">
    /// If true, the image never uses <paramref name="dataPointer"/> after this method returns. If false,
    /// the image may use the data directly, so it must stay valid until the image is disposed.
    /// </param>
    /// <returns>The image, or <c>null</c> if no decoder can load the data.</returns>
    /// <exception cref="InvalidOperationException">The data is an invalid or unsupported DDS file.</exception>
    public static unsafe Image? Load(IntPtr dataPointer, int dataSize, bool makeACopy = false)
    {
        var image = _registry.Load(dataPointer, dataSize, makeACopy);
        var size = dataPointer == IntPtr.Zero ? 0 : Math.Max(dataSize, 0);
        return WarnIfNull(image, new ReadOnlySpan<byte>((void*)dataPointer, size));
    }

    // ---- Saving ----

    /// <summary>Saves this image to a stream in the specified format.</summary>
    /// <exception cref="NotSupportedException">No encoder is registered for the file type.</exception>
    public void Save(Stream imageStream, ImageFileType fileType)
    {
        var encoder = _registry.GetEncoder(fileType);
        encoder.Save(PixelBuffers, PixelBuffers.Length, Description, imageStream, fileType);
    }

    /// <summary>Saves this image to a file in the specified format, replacing an existing file.</summary>
    /// <remarks>If saving fails, an existing file is not changed.</remarks>
    /// <exception cref="NotSupportedException">No encoder is registered for the file type.</exception>
    public void Save(string fileName, ImageFileType fileType)
    {
        // Write a temporary file first, so that an existing file is kept if saving fails
        var path = Path.GetFullPath(fileName);
        var temporaryPath = Path.Join(Path.GetDirectoryName(path), Path.GetRandomFileName());
        try
        {
            using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.ReadWrite))
            {
                Save(stream, fileType);
            }
            File.Move(temporaryPath, path, overwrite: true);
        }
        catch
        {
            File.Delete(temporaryPath);
            throw;
        }
    }

    // ---- Internal initialization ----

    internal unsafe void Initialize(
        ImageDescription description,
        IntPtr dataPointer,
        int offset,
        PitchFlags pitchFlags = PitchFlags.None
    )
    {
        description = ValidateDescription(description);

        // Calculate image array layout
        _mipMapToZIndex = CalculateImageArray(
            description,
            pitchFlags,
            out var pixelBufferCount,
            out var totalSize
        );
        if (totalSize > int.MaxValue || pixelBufferCount > Array.MaxLength)
        {
            throw new InvalidOperationException(
                $"The image is too large: {totalSize} bytes in {pixelBufferCount} pixel buffers"
            );
        }
        _totalSizeInBytes = (int)totalSize;
        _mipmapDescriptions = CalculateMipMapDescriptions(description, pitchFlags);
        _zBufferCountPerArraySlice = _mipMapToZIndex[^1];

        // Allocate pixel buffer array
        PixelBuffers = new PixelBuffer[pixelBufferCount];

        // The image only owns a buffer it allocates itself
        _bufferIsDisposable = false;
        _buffer = dataPointer;

        if (dataPointer == IntPtr.Zero)
        {
            _buffer = Marshal.AllocHGlobal(_totalSizeInBytes);
            offset = 0;
            _bufferIsDisposable = true;
        }

        SetupImageArray(
            (IntPtr)((byte*)_buffer + offset),
            _totalSizeInBytes,
            description,
            pitchFlags,
            PixelBuffers
        );
        Description = description;
    }

    /// <summary>
    /// Validates the dimensions and resolves the mip level count of a description.
    /// </summary>
    private static ImageDescription ValidateDescription(ImageDescription description)
    {
        // Validate and resolve mip levels per dimension
        switch (description.Dimension)
        {
            case TextureDimension.Texture2D:
            case TextureDimension.TextureCube:
                if (
                    description.Width <= 0
                    || description.Height <= 0
                    || description.Depth != 1
                    || description.ArraySize <= 0
                )
                    throw new InvalidOperationException(
                        "Invalid Width/Height/Depth/ArraySize for Image 2D"
                    );
                if (
                    description.Dimension == TextureDimension.TextureCube
                    && (description.ArraySize % 6) != 0
                )
                    throw new InvalidOperationException(
                        "TextureCube must have an arraysize that is a multiple of 6"
                    );
                description.MipLevels = PitchCalculator.CalculateMipLevels(
                    description.Width,
                    description.Height,
                    description.MipLevels
                );
                break;

            case TextureDimension.Texture3D:
                if (
                    description.Width <= 0
                    || description.Height <= 0
                    || description.Depth <= 0
                    || description.ArraySize != 1
                )
                    throw new InvalidOperationException(
                        "Invalid Width/Height/Depth/ArraySize for Image 3D"
                    );
                description.MipLevels = PitchCalculator.CalculateMipLevels(
                    description.Width,
                    description.Height,
                    description.Depth,
                    description.MipLevels
                );
                break;

            default:
                throw new InvalidOperationException(
                    $"Unsupported texture dimension: {description.Dimension}"
                );
        }

        return description;
    }

    /// <summary>
    /// Computes the size in bytes of all pixel data of an image without allocating it.
    /// </summary>
    /// <exception cref="InvalidOperationException">The description is invalid or too large.</exception>
    internal static long ComputeTotalSizeInBytes(ImageDescription description, PitchFlags pitchFlags)
    {
        CalculateImageArray(ValidateDescription(description), pitchFlags, out _, out var totalSize);
        return totalSize;
    }

    /// <summary>
    /// Calculates the total pixel buffer count and total size in bytes for the image layout.
    /// Returns a list mapping mip level → starting z-buffer index within one array slice.
    /// </summary>
    private static List<int> CalculateImageArray(
        ImageDescription desc,
        PitchFlags pitchFlags,
        out long bufferCount,
        out long pixelSizeInBytes
    )
    {
        // Every array slice has the same layout, so only one is calculated.
        long sliceSize = 0;
        long sliceBufferCount = 0;
        var mipMapToZIndex = new List<int>();
        int w = desc.Width,
            h = desc.Height,
            d = desc.Depth;
        try
        {
            checked
            {
                for (var i = 0; i < desc.MipLevels; i++)
                {
                    PitchCalculator.ComputePitch(
                        desc.Format,
                        w,
                        h,
                        out _,
                        out var slicePitch,
                        out _,
                        out _,
                        pitchFlags
                    );
                    mipMapToZIndex.Add((int)sliceBufferCount);
                    sliceSize += (long)d * slicePitch;
                    sliceBufferCount += d;
                    if (h > 1)
                        h >>= 1;
                    if (w > 1)
                        w >>= 1;
                    if (d > 1)
                        d >>= 1;
                }
                mipMapToZIndex.Add((int)sliceBufferCount); // sentinel: total z-buffers per slice
                pixelSizeInBytes = sliceSize * desc.ArraySize;
                bufferCount = sliceBufferCount * desc.ArraySize;
            }
        }
        catch (OverflowException ex)
        {
            throw new InvalidOperationException(
                $"The image is too large: {desc.Width}x{desc.Height}x{desc.Depth}, {desc.ArraySize} array slices, {desc.Format}",
                ex
            );
        }
        return mipMapToZIndex;
    }

    private static MipMapDescription[] CalculateMipMapDescriptions(
        ImageDescription desc,
        PitchFlags pitchFlags
    )
    {
        int w = desc.Width,
            h = desc.Height,
            d = desc.Depth;
        var mipmaps = new MipMapDescription[desc.MipLevels];
        for (var level = 0; level < desc.MipLevels; level++)
        {
            PitchCalculator.ComputePitch(
                desc.Format,
                w,
                h,
                out var rowPitch,
                out var slicePitch,
                out var wPacked,
                out var hPacked,
                pitchFlags
            );
            mipmaps[level] = new MipMapDescription(w, h, d, rowPitch, slicePitch, wPacked, hPacked);
            if (h > 1)
                h >>= 1;
            if (w > 1)
                w >>= 1;
            if (d > 1)
                d >>= 1;
        }
        return mipmaps;
    }

    private static unsafe void SetupImageArray(
        IntPtr buffer,
        int pixelSize,
        ImageDescription desc,
        PitchFlags pitchFlags,
        PixelBuffer[] output
    )
    {
        var index = 0;
        var pixels = (byte*)buffer;
        for (var item = 0; item < desc.ArraySize; item++)
        {
            int w = desc.Width,
                h = desc.Height,
                d = desc.Depth;
            for (var level = 0; level < desc.MipLevels; level++)
            {
                PitchCalculator.ComputePitch(
                    desc.Format,
                    w,
                    h,
                    out var rowPitch,
                    out var slicePitch,
                    out _,
                    out _,
                    pitchFlags
                );
                for (var zSlice = 0; zSlice < d; zSlice++)
                {
                    output[index] = new PixelBuffer(
                        w,
                        h,
                        desc.Format,
                        rowPitch,
                        slicePitch,
                        (IntPtr)pixels
                    );
                    index++;
                    pixels += slicePitch;
                }
                if (h > 1)
                    h >>= 1;
                if (w > 1)
                    w >>= 1;
                if (d > 1)
                    d >>= 1;
            }
        }
    }
}
