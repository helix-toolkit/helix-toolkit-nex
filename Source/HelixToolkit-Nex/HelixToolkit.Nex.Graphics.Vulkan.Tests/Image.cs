namespace HelixToolkit.Nex.Tests.Vulkan;

[TestClass]
[TestCategory("GPURequired")]
public class Image
{
    private static IContext? _vkContext;
    private static readonly Random _rnd = new();

    [ClassInitialize]
    public static void ClassInit(TestContext context)
    {
        var config = new VulkanContextConfig { TerminateOnValidationError = true };
        _vkContext = VulkanBuilder.CreateHeadless(config);
    }

    [ClassCleanup]
    public static void ClassCleanup()
    {
        _vkContext?.Dispose();
    }

    [TestMethod]
    [DataRow(1, 1, Format.RGBA_F32)]
    [DataRow(1024, 1, Format.RGBA_F32)]
    [DataRow(1, 1024, Format.RGBA_F32)]
    [DataRow(1024, 1024, Format.RGBA_F32)]
    public unsafe void CreateImage(int width, int height, Format format)
    {
        var colors = Enumerable
            .Range(0, width * height)
            .Select(i => new Color4(
                _rnd.NextFloat(-1, 1),
                _rnd.NextFloat(-1, 1),
                _rnd.NextFloat(-1, 1),
                _rnd.NextFloat(-1, 1)
            ))
            .ToArray();
        using var pColors = colors.Pin(); // Pin the array to prevent garbage collection
        var size = (size_t)(colors.Length * NativeHelper.SizeOf<Color4>());
        var imageDesc = new TextureDesc
        {
            Format = format,
            Dimensions = new Dimensions((uint)width, (uint)height, 1),
            Usage =
                TextureUsageBits.Sampled | TextureUsageBits.Storage | TextureUsageBits.Attachment,
            NumMipLevels = 1,
            NumLayers = 1,
            Data = (nint)pColors.Pointer, // Use the pinned pointer for data
            DataSize = size,
        };
        TextureResource? image = null;
        var result = _vkContext?.CreateTexture(imageDesc, out image, "TestImage");
        Assert.IsTrue(
            result == ResultCode.Ok,
            "Image creation failed with error: " + result.ToString()
        );
        Assert.IsNotNull(image, "Image should not be null after creation.");
        Assert.IsTrue(image.Valid, "Image should be valid after creation.");
        var downloadedColors = new Color4[width * height];
        using var pDownloadedColors = downloadedColors.Pin(); // Pin the array to prevent garbage collection
        result = _vkContext
            ?.Download(
                image.Handle,
                new TextureRangeDesc() { Dimensions = imageDesc.Dimensions },
                (nint)pDownloadedColors.Pointer,
                size
            )
            .CheckResult(); // Download the image data
        Assert.IsTrue(
            result == ResultCode.Ok,
            "Image download failed with error: " + result.ToString()
        );
        // Verify that the downloaded colors match the original colors
        Assert.IsTrue(
            downloadedColors.SequenceEqual(colors),
            "Downloaded colors do not match the original colors."
        );
        // Clean up the image after the test
        image.Dispose();
    }

    [TestMethod]
    [DataRow(1, 1, Format.Z_F32)]
    [DataRow(1024, 1, Format.Z_F32)]
    [DataRow(1, 1024, Format.Z_F32)]
    [DataRow(1024, 1024, Format.Z_F32)]
    public unsafe void CreateDepthImage(int width, int height, Format format)
    {
        var data = Enumerable.Range(0, width * height).Select(i => _rnd.NextFloat(-1, 1)).ToArray();
        using var pData = data.Pin(); // Pin the array to prevent garbage collection
        var size = (size_t)(data.Length * NativeHelper.SizeOf<float>());
        var imageDesc = new TextureDesc
        {
            Format = format,
            Dimensions = new Dimensions((uint)width, (uint)height, 1),
            Usage = TextureUsageBits.Sampled | TextureUsageBits.Attachment,
            NumMipLevels = 1,
            NumLayers = 1,
            //data = (nint)pData.Pointer, // Use the pinned pointer for data
            //dataSize = size,
        };
        TextureResource? image = null;
        var result = _vkContext?.CreateTexture(imageDesc, out image, "TestDepth");
        Assert.IsTrue(
            result == ResultCode.Ok,
            "Depth Image creation failed with error: " + result.ToString()
        );
        Assert.IsNotNull(image, "Depth Image should not be null after creation.");
        Assert.IsTrue(image.Valid, "Depth Image should be valid after creation.");
        // Clean up the image after the test
        image.Dispose();
    }

    // Larger than the maximum staging buffer, so the upload has to be split
    [TestMethod]
    [DoNotParallelize]
    [DataRow(6000u, 6000u, 1u, Format.RGBA_UN8, DisplayName = "One 137 MiB layer")]
    [DataRow(4096u, 4096u, 3u, Format.RGBA_UN8, DisplayName = "192 MiB in 3 layers")]
    [DataRow(4096u, 2100u, 1u, Format.RGBA_F32, DisplayName = "Rows of 64 KiB")]
    public unsafe void CreateImage_LargerThanStagingBuffer(uint width, uint height, uint layers, Format format)
    {
        var bytesPerPixel = format == Format.RGBA_F32 ? 16u : 4u;
        var layerSize = width * height * bytesPerPixel;
        var data = new byte[layerSize * layers];
        new Random(1).NextBytes(data);
        if (format == Format.RGBA_F32)
        {
            // Avoid NaNs, which a copy may not preserve
            var floats = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(data.AsSpan());
            for (var i = 0; i < floats.Length; ++i)
            {
                floats[i] = i;
            }
        }
        fixed (byte* p = data)
        {
            var result = _vkContext!.CreateTexture(
                new TextureDesc
                {
                    Format = format,
                    Dimensions = new Dimensions(width, height, 1),
                    Usage = TextureUsageBits.Sampled,
                    NumMipLevels = 1,
                    NumLayers = layers,
                    Data = (nint)p,
                    DataSize = (size_t)data.Length,
                },
                out var image,
                "LargeImage"
            );
            Assert.AreEqual(ResultCode.Ok, result);
            using var _ = image;

            // Downloads are limited to the staging buffer size, so read the image in bands
            const uint BandHeight = 1000;
            var band = new byte[width * BandHeight * bytesPerPixel];
            fixed (byte* pBand = band)
            {
                for (var layer = 0u; layer < layers; ++layer)
                {
                    for (var y = 0u; y < height; y += BandHeight)
                    {
                        var rows = Math.Min(BandHeight, height - y);
                        var size = width * rows * bytesPerPixel;
                        Assert.AreEqual(
                            ResultCode.Ok,
                            _vkContext.Download(
                                image.Handle,
                                new TextureRangeDesc
                                {
                                    Offset = new Offset3D(0, (int)y, 0),
                                    Dimensions = new Dimensions(width, rows, 1),
                                    Layer = layer,
                                },
                                (nint)pBand,
                                size
                            )
                        );
                        Assert.IsTrue(
                            band.AsSpan(0, (int)size)
                                .SequenceEqual(
                                    data.AsSpan((int)((layer * layerSize) + (y * width * bytesPerPixel)), (int)size)
                                ),
                            $"Layer {layer} differs in the rows from {y}."
                        );
                    }
                }
            }

            if (layerSize > 128 * 1024 * 1024)
            {
                Assert.AreEqual(
                    ResultCode.OutOfMemory,
                    _vkContext.Download(
                        image.Handle,
                        new TextureRangeDesc { Dimensions = new Dimensions(width, height, 1) },
                        (nint)p,
                        layerSize
                    )
                );
            }
        }
    }

    [TestMethod]
    [DataRow(1u, 1u, 1u, 64u * 64u * 4u - 1u, DisplayName = "One byte short")]
    [DataRow(2u, 1u, 2u, 64u * 64u * 4u, DisplayName = "Missing layer")]
    [DataRow(1u, 2u, 2u, 64u * 64u * 4u, DisplayName = "Missing mip level")]
    public unsafe void CreateImage_WithTooLittleData_Fails(uint layers, uint mips, uint dataMips, uint size)
    {
        var data = new byte[size];
        fixed (byte* p = data)
        {
            var result = _vkContext!.CreateTexture(
                new TextureDesc
                {
                    Format = Format.RGBA_UN8,
                    Dimensions = new Dimensions(64, 64, 1),
                    Usage = TextureUsageBits.Sampled,
                    NumMipLevels = mips,
                    DataNumMipLevels = Math.Min(mips, dataMips),
                    NumLayers = layers,
                    Data = (nint)p,
                    DataSize = size,
                },
                out var image,
                "ShortImage"
            );
            Assert.AreEqual(ResultCode.ArgumentOutOfRange, result);
            Assert.IsFalse(image.Valid);
        }
    }

    [TestMethod]
    public unsafe void Upload_SingleMipLevel_NeedsOnlyItsOwnData()
    {
        using var image = _vkContext!.CreateTexture(
            new TextureDesc
            {
                Format = Format.RGBA_UN8,
                Dimensions = new Dimensions(64, 64, 1),
                Usage = TextureUsageBits.Sampled,
                NumMipLevels = 3,
                NumLayers = 1,
            },
            "MipImage"
        );
        var data = new byte[16 * 16 * 4];
        new Random(2).NextBytes(data);
        var downloaded = new byte[data.Length];
        var range = new TextureRangeDesc
        {
            Dimensions = new Dimensions(16, 16, 1),
            MipLevel = 2,
            NumMipLevels = 1,
        };
        fixed (byte* p = data, pDownloaded = downloaded)
        {
            Assert.AreEqual(ResultCode.Ok, _vkContext!.Upload(image.Handle, range, (nint)p, (size_t)data.Length));
            Assert.AreEqual(
                ResultCode.ArgumentOutOfRange,
                _vkContext.Download(image.Handle, range, (nint)pDownloaded, (size_t)data.Length - 1)
            );
            Assert.AreEqual(
                ResultCode.Ok,
                _vkContext.Download(image.Handle, range, (nint)pDownloaded, (size_t)data.Length)
            );
        }
        Assert.IsTrue(downloaded.AsSpan().SequenceEqual(data));
    }

    [TestMethod]
    [DataRow(Format.R_UN8, 1u)]
    [DataRow(Format.R_UN16, 2u)]
    [DataRow(Format.RG_UN8, 2u)]
    [DataRow(Format.RG_UN16, 4u)]
    [DataRow(Format.R_UI32, 4u)]
    [DataRow(Format.RG_UI32, 8u)]
    [DataRow(Format.RGBA_UI32, 16u)]
    [DataRow(Format.BC7_RGBA, 0u)]
    public unsafe void Download_NeedsTheSizeOfTheFormat(Format format, uint bytesPerPixel)
    {
        // Not a multiple of the block size of BC7, which stores 3 x 2 blocks of 16 bytes
        const uint Width = 10;
        const uint Height = 6;
        var data = new byte[format == Format.BC7_RGBA ? 3 * 2 * 16 : Width * Height * bytesPerPixel];
        new Random(5).NextBytes(data);
        var size = (size_t)data.Length;
        var downloaded = new byte[data.Length];
        fixed (byte* p = data, pDownloaded = downloaded)
        {
            Assert.AreEqual(
                ResultCode.Ok,
                _vkContext!.CreateTexture(
                    new TextureDesc
                    {
                        Format = format,
                        Dimensions = new Dimensions(Width, Height, 1),
                        Usage = TextureUsageBits.Sampled,
                        NumMipLevels = 1,
                        NumLayers = 1,
                        Data = (nint)p,
                        DataSize = size,
                    },
                    out var image,
                    "FormatImage"
                )
            );
            using var _ = image;
            var range = new TextureRangeDesc { Dimensions = new Dimensions(Width, Height, 1) };
            Assert.AreEqual(
                ResultCode.ArgumentOutOfRange,
                _vkContext.Download(image.Handle, range, (nint)pDownloaded, size - 1)
            );
            Assert.AreEqual(ResultCode.Ok, _vkContext.Download(image.Handle, range, (nint)pDownloaded, size));
        }
        Assert.IsTrue(downloaded.AsSpan().SequenceEqual(data));
    }

    [TestMethod]
    public unsafe void Create3DImage_UploadsEverySlice()
    {
        var data = new byte[32 * 16 * 8 * 4];
        new Random(3).NextBytes(data);
        fixed (byte* p = data)
        {
            using var image = _vkContext!.CreateTexture(
                new TextureDesc
                {
                    Type = TextureType.Texture3D,
                    Format = Format.RGBA_UN8,
                    Dimensions = new Dimensions(32, 16, 8),
                    Usage = TextureUsageBits.Sampled,
                    NumMipLevels = 1,
                    NumLayers = 1,
                },
                "Image3D"
            );
            var range = new TextureRangeDesc { Dimensions = new Dimensions(32, 16, 8) };
            Assert.AreEqual(
                ResultCode.ArgumentOutOfRange,
                _vkContext!.Upload(image.Handle, range, (nint)p, (size_t)data.Length - 1)
            );
            Assert.AreEqual(ResultCode.Ok, _vkContext!.Upload(image.Handle, range, (nint)p, (size_t)data.Length));

            var downloaded = new byte[data.Length];
            fixed (byte* pDownloaded = downloaded)
            {
                Assert.AreEqual(
                    ResultCode.Ok,
                    _vkContext.Download(image.Handle, range, (nint)pDownloaded, (size_t)data.Length)
                );
            }
            Assert.IsTrue(downloaded.AsSpan().SequenceEqual(data));
        }
    }

    [TestMethod]
    [DoNotParallelize]
    public unsafe void Buffer_LargerThanStagingBuffer_RoundTrips()
    {
        const int size = 150 * 1024 * 1024;
        var maxSize = _vkContext!.GetMaxStorageBufferRange();
        if (maxSize < size)
        {
            // The staging buffer is never larger than this limit, so no buffer can exceed it here.
            Assert.Inconclusive($"The device limits buffers to {maxSize} bytes.");
        }
        var data = new byte[size];
        new Random(4).NextBytes(data);
        fixed (byte* p = data)
        {
            Assert.AreEqual(
                ResultCode.Ok,
                _vkContext!.CreateBuffer(
                    new BufferDesc(
                        BufferUsageBits.Storage,
                        StorageType.Device,
                        (nint)p,
                        (size_t)data.Length
                    ),
                    out var buffer,
                    "LargeBuffer"
                )
            );
            using var _ = buffer;
            var downloaded = new byte[data.Length];
            fixed (byte* pDownloaded = downloaded)
            {
                Assert.AreEqual(
                    ResultCode.Ok,
                    _vkContext.Download(buffer.Handle, (nint)pDownloaded, (size_t)data.Length, 0)
                );
                // offset + size wraps around in 32 bits
                Assert.AreEqual(
                    ResultCode.ArgumentOutOfRange,
                    _vkContext.Download(buffer.Handle, (nint)pDownloaded, 16, uint.MaxValue - 7)
                );
                Assert.AreEqual(
                    ResultCode.ArgumentOutOfRange,
                    _vkContext.Upload(buffer.Handle, uint.MaxValue - 7, (nint)p, 16)
                );
            }
            Assert.IsTrue(downloaded.AsSpan().SequenceEqual(data));
        }
    }
}
