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

    private static unsafe byte[] Download(TextureResource texture, Image image, int layer, int level)
    {
        var mip = image.GetMipMapDescription(level);
        var data = new byte[mip.DepthStride * mip.Depth];
        fixed (byte* p = data)
        {
            Assert.AreEqual(
                ResultCode.Ok,
                _context!.Download(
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

    private static async Task<TextureResource> CreateTexture(Image image, bool useAsync, bool generateMipmaps = false)
    {
        if (!useAsync)
        {
            return TextureCreator.CreateTexture(_context!, image, generateMipmaps);
        }
        var (result, texture, upload) = TextureCreator.CreateTextureAsyncWithResource(
            _context!,
            image,
            generateMipmaps
        );
        Assert.AreEqual(ResultCode.Ok, result);
        Assert.AreEqual(ResultCode.Ok, (await upload).Result);
        return texture;
    }

    private static async Task AssertRoundTrips(Image image, bool useAsync)
    {
        using var texture = await CreateTexture(image, useAsync);
        for (var layer = 0; layer < image.Description.ArraySize; layer++)
        {
            for (var level = 0; level < image.Description.MipLevels; level++)
            {
                Assert.IsTrue(
                    Expected(image, layer, level).SequenceEqual(Download(texture, image, layer, level)),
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
    [DataRow(false)]
    [DataRow(true)]
    public async Task CompressedCube_KeepsItsData(bool useAsync)
    {
        // The smallest mip levels are smaller than a block
        using var image = CreateRandomImage(TextureDimension.TextureCube, 1, 6, 6, Format.BC7_RGBA);
        await AssertRoundTrips(image, useAsync);
    }
}
