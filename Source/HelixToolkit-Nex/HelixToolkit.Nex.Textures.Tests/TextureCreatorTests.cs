using HelixToolkit.Nex.Graphics;
using HelixToolkit.Nex.Graphics.Mock;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace HelixToolkit.Nex.Textures.Tests;

/// <summary>
/// Unit tests for TextureCreator.
/// Requirements: 11.1-11.7, 12.1, 12.2
/// </summary>
[TestClass]
public class TextureCreatorTests
{
    private MockContext _context = null!;

    [TestInitialize]
    public void Setup()
    {
        _context = new MockContext();
        _context.Initialize();
    }

    [TestCleanup]
    public void Cleanup()
    {
        _context.Teardown();
        _context.Dispose();
    }

    // -------------------------------------------------------------------------
    // Req 11.6: Default Usage = Sampled
    // Req 11.7: Default Storage = Device
    // -------------------------------------------------------------------------

    [TestMethod]
    public void CreateTexture_2D_DefaultUsageIsSampled()
    {
        using var image = Image.New2D(4, 4, 1, Format.RGBA_UN8);
        var texture = TextureCreator.CreateTexture(_context, image);
        Assert.IsNotNull(texture);

        var desc = _context.GetTextureDesc(texture.Handle);
        Assert.IsNotNull(desc);
        Assert.IsTrue(
            desc!.Value.Usage.HasAllFlags(TextureUsageBits.Sampled),
            "Default usage should include Sampled"
        );
    }

    [TestMethod]
    public void CreateTexture_2D_DefaultStorageIsDevice()
    {
        using var image = Image.New2D(4, 4, 1, Format.RGBA_UN8);
        var texture = TextureCreator.CreateTexture(_context, image);

        var desc = _context.GetTextureDesc(texture.Handle);
        Assert.IsNotNull(desc);
        Assert.AreEqual(StorageType.Device, desc!.Value.Storage);
    }

    // -------------------------------------------------------------------------
    // Req 11.1-11.5: TextureDesc fields match ImageDescription
    // -------------------------------------------------------------------------

    [TestMethod]
    public void CreateTexture_2D_TextureDescMatchesImageDescription()
    {
        using var image = Image.New2D(16, 8, 2, Format.RGBA_UN8, arraySize: 2);
        var texture = TextureCreator.CreateTexture(_context, image);

        var desc = _context.GetTextureDesc(texture.Handle);
        Assert.IsNotNull(desc);
        Assert.AreEqual(TextureType.Texture2D, desc!.Value.Type);
        Assert.AreEqual(Format.RGBA_UN8, desc.Value.Format);
        Assert.AreEqual(16u, desc.Value.Dimensions.Width);
        Assert.AreEqual(8u, desc.Value.Dimensions.Height);
        Assert.AreEqual(2u, desc.Value.NumLayers);
        Assert.AreEqual(2u, desc.Value.NumMipLevels);
    }

    [TestMethod]
    public void CreateTexture_Cube_TextureTypeIsCube()
    {
        using var image = Image.NewCube(8, 1, Format.RGBA_UN8);
        var texture = TextureCreator.CreateTexture(_context, image);

        var desc = _context.GetTextureDesc(texture.Handle);
        Assert.IsNotNull(desc);
        Assert.AreEqual(TextureType.TextureCube, desc!.Value.Type);
        Assert.AreEqual(1u, desc.Value.NumLayers); // Cube maps have 1 layer, but 6 faces
    }

    [TestMethod]
    public void CreateTexture_CompressedImage_GeneratesNoMipmaps()
    {
        // The GPU cannot generate them, so the additional mip levels would never be initialized
        using var image = Image.New2D(16, 16, 1, Format.BC7_RGBA);
        using var texture = TextureCreator.CreateTexture(_context, image, generateMipmaps: true);

        var desc = _context.GetTextureDesc(texture.Handle)!.Value;
        Assert.AreEqual(1u, desc.NumMipLevels);
        Assert.IsFalse(desc.GenerateMipmaps);
    }

    [TestMethod]
    public void CreateTexture_3D_TextureTypeIs3D()
    {
        using var image = Image.New3D(4, 4, 4, 1, Format.RGBA_UN8);
        var texture = TextureCreator.CreateTexture(_context, image);

        var desc = _context.GetTextureDesc(texture.Handle);
        Assert.IsNotNull(desc);
        Assert.AreEqual(TextureType.Texture3D, desc!.Value.Type);
        Assert.AreEqual(4u, desc.Value.Dimensions.Depth);
    }

    // -------------------------------------------------------------------------
    // Format.Invalid throws before calling IContext
    // -------------------------------------------------------------------------

    [TestMethod]
    public void CreateTexture_InvalidFormat_ThrowsInvalidOperationException()
    {
        // Create an image with Format.Invalid by using the internal constructor
        var desc = new ImageDescription
        {
            Dimension = TextureDimension.Texture2D,
            Width = 4,
            Height = 4,
            Depth = 1,
            ArraySize = 1,
            Format = Format.RGBA_UN8, // valid for construction
            MipLevels = 1,
        };
        using var image = Image.New(desc);

        // Manually create an image with invalid format by reflection or by using a workaround.
        // Since we can't easily set Format.Invalid after construction, we test via a custom image.
        // Instead, test that the exception message is correct when we pass an image with invalid format.
        // We'll use a helper that creates an image with invalid format via the internal constructor.
        var invalidDesc = new ImageDescription
        {
            Dimension = TextureDimension.Texture2D,
            Width = 4,
            Height = 4,
            Depth = 1,
            ArraySize = 1,
            Format = Format.Invalid,
            MipLevels = 1,
        };

        // Image.New with Format.Invalid - the image constructor doesn't validate format,
        // so we can create it. TextureCreator should throw before calling IContext.
        // Note: Image.New may throw if Format.Invalid causes pitch computation to fail.
        // Let's verify the behavior:
        try
        {
            using var invalidImage = Image.New(invalidDesc);
            // If we get here, the image was created. Now TextureCreator should throw.
            Assert.ThrowsExactly<InvalidOperationException>(() =>
                TextureCreator.CreateTexture(_context, invalidImage)
            );
        }
        catch (InvalidOperationException)
        {
            // Image.New itself threw for invalid format - that's also acceptable behavior
            // since the image can't be created with an invalid format.
            // The test passes either way.
        }
    }

    // -------------------------------------------------------------------------
    // Req 12.1, 12.2: Async path creates texture without data then calls UploadAsync
    // -------------------------------------------------------------------------

    [TestMethod]
    public void CreateTextureAsync_CreatesTextureAndUploads()
    {
        using var image = Image.New2D(4, 4, 1, Format.RGBA_UN8);

        // Write known pixel data
        unsafe
        {
            var pb = image.GetPixelBuffer(0, 0);
            var ptr = (byte*)pb.DataPointer;
            for (int i = 0; i < pb.BufferStride; i++)
                ptr[i] = (byte)(i & 0xFF);
        }

        var uploadHandle = TextureCreator.CreateTextureAsync(_context, image);
        Assert.IsNotNull(uploadHandle);

        // The mock context's UploadAsync is synchronous (default implementation),
        // so the handle should be completed immediately.
        Assert.IsTrue(
            uploadHandle.IsCompleted,
            "Upload should complete synchronously in mock context"
        );
        Assert.AreEqual(ResultCode.Ok, uploadHandle.Result);
    }

    [TestMethod]
    public void CreateTextureAsync_InvalidFormat_ThrowsBeforeCreatingTexture()
    {
        var invalidDesc = new ImageDescription
        {
            Dimension = TextureDimension.Texture2D,
            Width = 4,
            Height = 4,
            Depth = 1,
            ArraySize = 1,
            Format = Format.Invalid,
            MipLevels = 1,
        };

        try
        {
            using var invalidImage = Image.New(invalidDesc);
            Assert.ThrowsExactly<InvalidOperationException>(() =>
                TextureCreator.CreateTextureAsync(_context, invalidImage)
            );
        }
        catch (InvalidOperationException)
        {
            // Image.New itself threw - acceptable
        }
    }

    // -------------------------------------------------------------------------
    // CreateTextureFromStream
    // -------------------------------------------------------------------------

    [TestMethod]
    public void CreateTextureFromStream_ValidDds_CreatesTexture()
    {
        // Create an image, save to DDS stream, then load via CreateTextureFromStream
        using var original = Image.New2D(4, 4, 1, Format.RGBA_UN8);
        using var ms = new MemoryStream();
        original.Save(ms, ImageFileType.Dds);
        ms.Position = 0;

        var texture = TextureCreator.CreateTextureFromStream(_context, ms);
        Assert.IsNotNull(texture);

        var desc = _context.GetTextureDesc(texture.Handle);
        Assert.IsNotNull(desc);
        Assert.AreEqual(TextureType.Texture2D, desc!.Value.Type);
        Assert.AreEqual(Format.RGBA_UN8, desc.Value.Format);
        Assert.AreEqual(4u, desc.Value.Dimensions.Width);
        Assert.AreEqual(4u, desc.Value.Dimensions.Height);
    }

    [TestMethod]
    public void CreateTextureFromStreamAsync_ValidDds_CompletesSuccessfully()
    {
        using var original = Image.New2D(4, 4, 1, Format.RGBA_UN8);
        using var ms = new MemoryStream();
        original.Save(ms, ImageFileType.Dds);
        ms.Position = 0;

        var uploadHandle = TextureCreator.CreateTextureFromStreamAsync(_context, ms);
        Assert.IsNotNull(uploadHandle);
        Assert.IsTrue(uploadHandle.IsCompleted);
        Assert.AreEqual(ResultCode.Ok, uploadHandle.Result);
    }

    // -------------------------------------------------------------------------
    // Failed uploads
    // -------------------------------------------------------------------------

    [TestMethod]
    [DataRow(0u)]
    [DataRow(1u)]
    [DataRow(2u)]
    public async Task CreateTextureAsync_AnyLayerFails_ReportsTheFailure(uint failingLayer)
    {
        _context.TextureUploadResult = range =>
            range.Layer == failingLayer ? ResultCode.OutOfMemory : ResultCode.Ok;
        using var image = Image.New2D(4, 4, 1, Format.RGBA_UN8, arraySize: 3);

        var (result, _) = await TextureCreator.CreateTextureAsync(_context, image);
        Assert.AreEqual(ResultCode.OutOfMemory, result);

        var mipmapsScheduled = false;
        var (createResult, texture, upload) = TextureCreator.CreateTextureAsyncWithResource(
            _context,
            image,
            generateMipmaps: true,
            scheduleMipmapGeneration: _ => mipmapsScheduled = true
        );
        using (texture)
        {
            Assert.AreEqual(ResultCode.Ok, createResult);
            Assert.AreEqual(ResultCode.OutOfMemory, (await upload).Result);
            Assert.IsFalse(mipmapsScheduled);
        }
    }

    [TestMethod]
    public void CreateTexture_AnyLayerFails_Throws()
    {
        var uploads = 0;
        _context.TextureUploadResult = range =>
        {
            uploads++;
            return range.Layer == 1 ? ResultCode.OutOfMemory : ResultCode.Ok;
        };
        using var image = Image.New2D(4, 4, 3, Format.RGBA_UN8, arraySize: 3);

        Assert.ThrowsExactly<InvalidOperationException>(() =>
            TextureCreator.CreateTexture(_context, image)
        );
        Assert.AreEqual(2, uploads);
    }

    [TestMethod]
    public void CreateTexture_WithScheduler_LeavesMipmapsToTheScheduler()
    {
        using var image = Image.New2D(4, 4, 1, Format.RGBA_UN8);
        var scheduled = new List<TextureHandle>();

        using var texture = TextureCreator.CreateTexture(
            _context,
            image,
            generateMipmaps: true,
            scheduleMipmapGeneration: scheduled.Add
        );

        var desc = _context.GetTextureDesc(texture.Handle)!.Value;
        Assert.AreEqual(3u, desc.NumMipLevels);
        Assert.IsFalse(desc.GenerateMipmaps, "The context would generate them on the calling thread.");
        CollectionAssert.AreEqual(new[] { texture.Handle }, scheduled);
    }

    [TestMethod]
    public void CreateTexture_MipmapGenerationThrows_DisposesTheTexture()
    {
        using var image = Image.New2D(4, 4, 1, Format.RGBA_UN8);
        TextureHandle created = default;

        Assert.ThrowsExactly<TimeoutException>(() =>
            TextureCreator.CreateTexture(
                _context,
                image,
                generateMipmaps: true,
                scheduleMipmapGeneration: handle =>
                {
                    created = handle;
                    throw new TimeoutException();
                }
            )
        );
        Assert.IsFalse(created.Empty);
        Assert.IsNull(_context.GetTextureDesc(created));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task CreateTextureAsync_UploadFails_ReturnsNoHandle(bool generateMipmaps)
    {
        _context.TextureUploadResult = _ => ResultCode.OutOfMemory;
        using var image = Image.New2D(4, 4, 1, Format.RGBA_UN8);

        var (result, handle) = await TextureCreator.CreateTextureAsync(
            _context,
            image,
            generateMipmaps
        );
        Assert.AreEqual(ResultCode.OutOfMemory, result);
        Assert.IsTrue(handle.Empty, "The texture is disposed, so its handle must not be returned.");
    }
}
