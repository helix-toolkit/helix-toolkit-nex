using HelixToolkit.Nex.Graphics.Vulkan;
using HelixToolkit.Nex.Textures;

namespace HelixToolkit.Nex.Engine.Tests;

/// <summary>
/// Uploads images through <see cref="TextureCreator"/> and compares every subresource of the texture
/// with the image.
/// </summary>
[TestClass]
[TestCategory("GPURequired")]
[TestCategory("Integration")]
public class TextureLoadingTests
{
    private static IContext? _context;

    [ClassInitialize]
    public static void ClassInit(TestContext context)
    {
        _context = VulkanBuilder.CreateHeadless(new VulkanContextConfig { TerminateOnValidationError = true });
    }

    [ClassCleanup]
    public static void ClassCleanup()
    {
        _context?.Dispose();
    }

    private static unsafe Image CreateRandomImage(
        TextureDimension dimension,
        int depth,
        int arraySize,
        int mipLevels,
        Format format = Format.RGBA_UN8
    )
    {
        var image = Image.New(
            new ImageDescription
            {
                Dimension = dimension,
                Width = 32,
                Height = dimension switch
                {
                    TextureDimension.TextureCube => 32,
                    TextureDimension.Texture3D => 16, // Mip levels of volumes need powers of two
                    _ => 20,
                },
                Depth = depth,
                ArraySize = arraySize,
                Format = format,
                MipLevels = mipLevels,
            }
        );
        new Random(1).NextBytes(new Span<byte>((void*)image.DataPointer, image.TotalSizeInBytes));
        return image;
    }

    private static unsafe byte[] Download(
        TextureResource texture,
        Image image,
        int layer,
        int level,
        IContext? context = null
    )
    {
        var mip = image.GetMipMapDescription(level);
        var data = new byte[mip.DepthStride * mip.Depth];
        fixed (byte* p = data)
        {
            Assert.AreEqual(
                ResultCode.Ok,
                (context ?? _context!).Download(
                    texture.Handle,
                    new TextureRangeDesc
                    {
                        Dimensions = new Dimensions((uint)mip.Width, (uint)mip.Height, (uint)mip.Depth),
                        Layer = (uint)layer,
                        MipLevel = (uint)level,
                    },
                    (nint)p,
                    (uint)data.Length
                )
            );
        }
        return data;
    }

    private static async Task<TextureResource> CreateTexture(
        Image image,
        bool useAsync,
        bool generateMipmaps = false,
        IContext? context = null
    )
    {
        context ??= _context!;
        if (!useAsync)
        {
            return TextureCreator.CreateTexture(context, image, generateMipmaps);
        }
        var (result, texture, upload) = TextureCreator.CreateTextureAsyncWithResource(
            context,
            image,
            generateMipmaps
        );
        Assert.AreEqual(ResultCode.Ok, result);
        Assert.AreEqual(ResultCode.Ok, (await upload).Result);
        return texture;
    }

    private static async Task AssertRoundTrips(Image image, bool useAsync, IContext? context = null)
    {
        using var texture = await CreateTexture(image, useAsync, context: context);
        for (var layer = 0; layer < image.Description.ArraySize; layer++)
        {
            for (var level = 0; level < image.Description.MipLevels; level++)
            {
                Assert.IsTrue(
                    Expected(image, layer, level).SequenceEqual(Download(texture, image, layer, level, context)),
                    $"Layer {layer} and mip level {level} differ."
                );
            }
        }
    }

    private static unsafe byte[] Expected(Image image, int layer, int level)
    {
        // The slices of a mip level are contiguous
        var mip = image.GetMipMapDescription(level);
        return new ReadOnlySpan<byte>(
            (void*)image.GetPixelBuffer(layer, 0, level).DataPointer,
            mip.DepthStride * mip.Depth
        ).ToArray();
    }

    [TestMethod]
    [DataRow(TextureDimension.Texture2D, 1, 1, false)]
    [DataRow(TextureDimension.Texture2D, 1, 4, false)]
    [DataRow(TextureDimension.Texture2D, 3, 1, false)]
    [DataRow(TextureDimension.Texture2D, 3, 4, false)]
    [DataRow(TextureDimension.Texture2D, 3, 4, true)]
    [DataRow(TextureDimension.TextureCube, 6, 1, false)]
    [DataRow(TextureDimension.TextureCube, 6, 6, false)]
    [DataRow(TextureDimension.TextureCube, 6, 6, true)]
    [DataRow(TextureDimension.TextureCube, 12, 1, false)]
    [DataRow(TextureDimension.TextureCube, 12, 3, false)]
    [DataRow(TextureDimension.TextureCube, 12, 3, true)]
    public async Task LayersAndMipLevels_KeepTheirData(
        TextureDimension dimension,
        int arraySize,
        int mipLevels,
        bool useAsync
    )
    {
        using var image = CreateRandomImage(dimension, 1, arraySize, mipLevels);
        await AssertRoundTrips(image, useAsync);
    }

    [TestMethod]
    [DataRow(0u, 6u, ResultCode.Ok)]
    [DataRow(6u, 6u, ResultCode.Ok)]
    [DataRow(0u, 12u, ResultCode.Ok)]
    [DataRow(0u, 0u, ResultCode.ArgumentError)]
    [DataRow(0u, 1u, ResultCode.ArgumentError)]
    [DataRow(0u, 8u, ResultCode.ArgumentError)]
    public void CubeViews_CountFaces(uint layer, uint numLayers, ResultCode expected)
    {
        using var image = CreateRandomImage(TextureDimension.TextureCube, 1, 12, 1);
        using var texture = TextureCreator.CreateTexture(_context!, image);
        var result = _context!.CreateTextureView(
            texture.Handle,
            new TextureViewDesc { Type = TextureType.TextureCube, Layer = layer, NumLayers = numLayers },
            out var view
        );
        using (view)
        {
            Assert.AreEqual(expected, result);
            Assert.AreEqual(expected == ResultCode.Ok, view.Valid);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task CompressedCube_KeepsItsData(bool useAsync)
    {
        // The smallest mip levels are smaller than a block
        using var image = CreateRandomImage(TextureDimension.TextureCube, 1, 6, 6, Format.BC7_RGBA);
        await AssertRoundTrips(image, useAsync);
    }

    [TestMethod]
    [DataRow(1, false)]
    [DataRow(1, true)]
    [DataRow(4, false)]
    [DataRow(4, true)]
    public async Task Volumes_KeepEverySlice(int mipLevels, bool useAsync)
    {
        using var image = CreateRandomImage(TextureDimension.Texture3D, 8, 1, mipLevels);
        await AssertRoundTrips(image, useAsync);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Volumes_GeneratedMipmaps_ContainEverySlice(bool useAsync)
    {
        using var image = CreateRandomImage(TextureDimension.Texture3D, 8, 1, 1);
        var sliceSize = image.GetMipMapDescription(0).DepthStride;
        unsafe
        {
            for (var z = 0; z < 8; z++)
            {
                new Span<byte>((void*)image.GetPixelBuffer(z, 0).DataPointer, sliceSize).Fill((byte)(z * 20));
            }
        }
        using var texture = await CreateTexture(image, useAsync, generateMipmaps: true);

        using var expected = Image.New3D(32, 16, 8, 4, Format.RGBA_UN8);
        var level1 = Download(texture, expected, 0, 1);
        for (var z = 0; z < 4; z++)
        {
            // The average of slices 2z and 2z + 1
            Assert.AreEqual((40 * z) + 10, level1[z * level1.Length / 4], 1, $"Slice {z}");
        }
        var level3 = Download(texture, expected, 0, 3);
        Assert.AreEqual(70, level3[0], 2);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Volumes_DeeperThanWide_SupportAllMipLevels(bool useAsync)
    {
        using var image = Image.New3D(4, 4, 16, 5, Format.RGBA_UN8);
        unsafe
        {
            new Random(1).NextBytes(new Span<byte>((void*)image.DataPointer, image.TotalSizeInBytes));
        }
        await AssertRoundTrips(image, useAsync);

        using var single = Image.New3D(4, 4, 16, 1, Format.RGBA_UN8);
        unsafe
        {
            new Span<byte>((void*)single.DataPointer, single.TotalSizeInBytes).Fill(100);
        }
        using var generated = await CreateTexture(single, useAsync, generateMipmaps: true);
        CollectionAssert.AreEqual(new byte[] { 100, 100, 100, 100 }, Download(generated, image, 0, 4));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task CompressedImage_GenerateMipmaps_KeepsOneMipLevel(bool useAsync)
    {
        using var image = CreateRandomImage(TextureDimension.Texture2D, 1, 1, 1, Format.BC7_RGBA);
        using var texture = await CreateTexture(image, useAsync, generateMipmaps: true);
        Assert.IsTrue(Expected(image, 0, 0).SequenceEqual(Download(texture, image, 0, 0)));
    }

    [TestMethod]
    public unsafe void PartialVolumeUpload_IsRejected()
    {
        using var image = CreateRandomImage(TextureDimension.Texture3D, 8, 1, 1);
        using var texture = TextureCreator.CreateTexture(_context!, image);
        Assert.AreEqual(
            ResultCode.NotSupported,
            _context!.Upload(
                texture.Handle,
                new TextureRangeDesc { Offset = new Offset3D(0, 0, 1), Dimensions = new Dimensions(32, 16, 1) },
                image.DataPointer,
                (uint)image.TotalSizeInBytes
            )
        );
        Assert.IsTrue(Expected(image, 0, 0).SequenceEqual(Download(texture, image, 0, 0)));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Volumes_LargerThanAStagingBatch_KeepEverySlice(bool useAsync)
    {
        // A slice has 256 KiB, so the first mip level needs three batches
        using var context = VulkanBuilder.CreateHeadless(
            new VulkanContextConfig
            {
                TerminateOnValidationError = true,
                MaxStagingBufferSize = 3 * 256 * 1024,
            }
        );
        using var image = Image.New3D(256, 256, 8, 2, Format.RGBA_UN8);
        unsafe
        {
            new Random(1).NextBytes(new Span<byte>((void*)image.DataPointer, image.TotalSizeInBytes));
        }
        await AssertRoundTrips(image, useAsync, context);
    }
}
