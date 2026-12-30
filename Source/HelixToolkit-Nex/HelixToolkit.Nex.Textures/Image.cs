using System.Runtime.InteropServices;
using HelixToolkit.Nex.Graphics;

namespace HelixToolkit.Nex.Textures;

/// <summary>
/// CPU-side container for pixel data. Manages an unmanaged memory buffer holding all pixel data
/// contiguously across array slices, mip levels, and z-slices.
/// </summary>
public sealed class Image : IDisposable
{
    // ---- Delegate types for the pluggable loader/saver registry ----

    /// <summary>
    /// Decodes an image. Returns <c>null</c> if the loader does not recognize the data. See
    /// <see cref="IImageDecoder.Decode"/> for the parameters.
    /// </summary>
    /// <remarks>
    /// Loaders must never free the data or the handle. When <c>makeACopy</c> is true, the returned image
    /// must not use the data, because it can become invalid as soon as the loader returns.
    /// </remarks>
    public delegate Image? ImageLoadDelegate(
        IntPtr dataPointer,
        int dataSize,
        bool makeACopy,
        GCHandle? handle
    );
    public delegate void ImageSaveDelegate(
        PixelBuffer[] pixelBuffers,
        int count,
        ImageDescription description,
        Stream imageStream
    );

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

    // ---- Static constructor: register built-in codecs ----

    static Image()
    {
        Register(ImageFileType.Dds, DDSCodec.LoadFromMemory, DDSCodec.SaveToStream);

        // Register SkiaSharp for all raster formats it supports.
        // Each entry shares the same decoder but uses a format-specific save delegate.
        Register(
            ImageFileType.Png,
            SkiaSharpDecoder.Instance.Decode,
            (pb, c, d, s) => SkiaSharpDecoder.SaveAs(pb, c, d, s, ImageFileType.Png)
        );
        Register(
            ImageFileType.Jpg,
            SkiaSharpDecoder.Instance.Decode,
            (pb, c, d, s) => SkiaSharpDecoder.SaveAs(pb, c, d, s, ImageFileType.Jpg)
        );

        Register(
            ImageFileType.Webp,
            SkiaSharpDecoder.Instance.Decode,
            (pb, c, d, s) => SkiaSharpDecoder.SaveAs(pb, c, d, s, ImageFileType.Webp)
        );

        // SkiaSharp supports decoding but not encoding these formats.
        Register(ImageFileType.Bmp, SkiaSharpDecoder.Instance.Decode, BmpEncoder.Instance.Save);
        Register(ImageFileType.Gif, SkiaSharpDecoder.Instance.Decode, null);

        // Register extra decoders/encoders for the formats SkiaSharp doesn't support.
        Register(ImageFileType.Tiff, TiffDecoder.Instance.Decode, TiffDecoder.Instance.Save);
        Register(ImageFileType.Tga, TgaDecoder.Instance.Decode, TgaDecoder.Instance.Save);
    }

    // ---- Static loader/saver registry ----

    private static readonly ImageLoaderRegistry _registry = new();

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
    /// The largest decoded size, in bytes, the TIFF, TGA and SkiaSharp decoders accept. Larger images
    /// are rejected before their pixels are allocated, because a tiny compressed file can declare huge
    /// dimensions. Defaults to 1 GiB (16384 x 16384 RGBA8).
    /// </summary>
    /// <remarks>
    /// DDS images are not affected: they are uncompressed containers, so their size is limited by the
    /// size of the file. No image can be larger than <see cref="int.MaxValue"/> bytes.
    /// </remarks>
    public static long MaxDecodedSizeInBytes { get; set; } = 1L << 30;

    /// <summary>
    /// Checks that an image decoded to four bytes per pixel has valid dimensions and respects
    /// <see cref="MaxDecodedSizeInBytes"/>.
    /// </summary>
    internal static bool IsDecodableSize(int width, int height)
    {
        return width > 0
            && height > 0
            && (long)width * height <= Math.Min(MaxDecodedSizeInBytes, int.MaxValue) / 4;
    }

    // ---- Constructors ----

    private Image() { }

    internal Image(
        ImageDescription description,
        IntPtr dataPointer,
        int offset,
        GCHandle? handle,
        PitchFlags pitchFlags = PitchFlags.None
    )
    {
        Initialize(description, dataPointer, offset, handle, pitchFlags);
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
        new Image(description, dataPointer, 0, null);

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
            0,
            null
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
            0,
            null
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
            0,
            null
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

    // ---- Loader/saver registry ----

    /// <summary>
    /// Registers a loader and/or saver for the specified image file type.
    /// At least one of <paramref name="loader"/> or <paramref name="saver"/> must be non-null.
    /// </summary>
    public static void Register(
        ImageFileType type,
        ImageLoadDelegate? loader,
        ImageSaveDelegate? saver
    )
    {
        _registry.Register(type, loader, saver);
    }

    // ---- Loading ----

    /// <summary>Loads an image from a managed byte array.</summary>
    public static Image? Load(byte[] buffer)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        var size = buffer.Length;

        // Pin large arrays on the LOH instead of copying
        if (size > (85 * 1024))
        {
            var handle = GCHandle.Alloc(buffer, GCHandleType.Pinned);
            Image? image = null;
            try
            {
                var data = handle.AddrOfPinnedObject();
                image = Load(data, size, false, handle);
                if (image is { _handle: null } && image._buffer >= data && image._buffer < data + size)
                {
                    // The loader wrapped the data without taking the handle
                    image._handle = handle;
                }
                return image;
            }
            finally
            {
                // Most decoders copy the pixels, and unknown or invalid data yields no image
                if (image?._handle == null)
                {
                    handle.Free();
                }
            }
        }

        unsafe
        {
            fixed (void* pbuffer = buffer)
                return Load((IntPtr)pbuffer, size, true, null);
        }
    }

    /// <summary>Loads an image from a stream.</summary>
    public static Image? Load(Stream imageStream)
    {
        using var ms = new MemoryStream();
        imageStream.CopyTo(ms);
        return Load(ms.ToArray());
    }

    /// <summary>Loads an image from a file.</summary>
    public static Image? Load(string fileName)
    {
        var data = File.ReadAllBytes(fileName);
        return Load(data);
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
    public static Image? Load(IntPtr dataPointer, int dataSize, bool makeACopy = false) =>
        Load(dataPointer, dataSize, makeACopy, null);

    internal static Image? Load(IntPtr dataPointer, int dataSize, bool makeACopy, GCHandle? handle)
    {
        return _registry.Load(dataPointer, dataSize, makeACopy, handle);
    }

    // ---- Saving ----

    /// <summary>Saves this image to a stream in the specified format.</summary>
    public void Save(Stream imageStream, ImageFileType fileType)
    {
        _registry.Save(fileType, PixelBuffers, PixelBuffers.Length, Description, imageStream);
    }

    /// <summary>Saves this image to a file in the specified format.</summary>
    public void Save(string fileName, ImageFileType fileType)
    {
        using var stream = File.OpenWrite(fileName);
        Save(stream, fileType);
    }

    // ---- Internal initialization ----

    internal unsafe void Initialize(
        ImageDescription description,
        IntPtr dataPointer,
        int offset,
        GCHandle? handle,
        PitchFlags pitchFlags = PitchFlags.None
    )
    {
        _handle = handle;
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
