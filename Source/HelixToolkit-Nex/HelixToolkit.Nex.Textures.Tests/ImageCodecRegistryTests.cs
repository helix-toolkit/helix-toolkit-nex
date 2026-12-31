using HelixToolkit.Nex.Graphics;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace HelixToolkit.Nex.Textures.Tests;

/// <summary>
/// Unit tests for registering image decoders and encoders. They change global state, so they must not
/// run in parallel with other tests.
/// </summary>
[TestClass]
[DoNotParallelize]
public class ImageCodecRegistryTests
{
    private sealed class TestEncoder(params ImageFileType[] fileTypes) : IImageEncoder
    {
        public IReadOnlyList<ImageFileType> FileTypes => fileTypes;

        public void Save(
            PixelBuffer[] pixelBuffers,
            int count,
            ImageDescription description,
            Stream stream,
            ImageFileType fileType
        ) => stream.Write(System.Text.Encoding.UTF8.GetBytes(fileType.Id));
    }

    /// <summary>A stream that cannot seek, such as a network stream.</summary>
    private sealed class ForwardOnlyStream(byte[] data) : MemoryStream(data)
    {
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }
    }

    private static unsafe Image NewImage(int size)
    {
        // The pixels of a new image are not initialized, but tests compare encoded images
        var image = Image.New2D(size, size, 1, Format.RGBA_UN8);
        new Span<byte>((void*)image.DataPointer, image.TotalSizeInBytes).Fill(0x7F);
        return image;
    }

    private static TestDecoder NewDecoder(int size) => new((_, _, _) => NewImage(size));

    private static byte[] Encode(ImageFileType fileType)
    {
        using var image = NewImage(16);
        using var stream = new MemoryStream();
        image.Save(stream, fileType);
        return stream.ToArray();
    }

    private static int? LoadedWidth(byte[] data)
    {
        using var image = Image.Load(data);
        return image?.Description.Width;
    }

    [TestMethod]
    [DataRow("Dds")]
    [DataRow("Png")]
    [DataRow("Jpg")]
    [DataRow("Webp")]
    [DataRow("Bmp")]
    [DataRow("Tiff")]
    [DataRow("Tga")]
    public void RegisterDecoder_OverridesBuiltInDecoder(string fileTypeId)
    {
        var data = Encode(new ImageFileType(fileTypeId));
        var decoder = NewDecoder(3);
        Image.RegisterDecoder(decoder);
        try
        {
            Assert.AreEqual(3, LoadedWidth(data));
        }
        finally
        {
            Assert.IsTrue(Image.UnregisterDecoder(decoder));
        }
        Assert.AreEqual(16, LoadedWidth(data));
        Assert.AreEqual(1, decoder.Calls);
        Assert.IsFalse(Image.UnregisterDecoder(decoder));
    }

    [TestMethod]
    public void RegisterDecoder_Again_KeepsOrder()
    {
        var first = NewDecoder(1);
        var second = NewDecoder(2);
        Image.RegisterDecoder(first);
        Image.RegisterDecoder(second);
        Image.RegisterDecoder(first);
        try
        {
            Assert.AreEqual(2, LoadedWidth(new byte[64]));
            Assert.IsTrue(Image.UnregisterDecoder(second));
            Assert.AreEqual(1, LoadedWidth(new byte[64]));
        }
        finally
        {
            Image.UnregisterDecoder(second);
            Assert.IsTrue(Image.UnregisterDecoder(first));
        }
        Assert.IsNull(LoadedWidth(new byte[64]));
    }

    [TestMethod]
    public void Load_UnrecognizedData_TriesDecoderOnce()
    {
        var decoder = new TestDecoder((_, _, _) => null);
        Image.RegisterDecoder(decoder);
        try
        {
            Assert.IsNull(LoadedWidth(new byte[64]));
            Assert.AreEqual(1, decoder.Calls);
        }
        finally
        {
            Image.UnregisterDecoder(decoder);
        }
    }

    [TestMethod]
    public void RegisterDecoder_WhileLoading_DoesNotThrow()
    {
        var data = Encode(ImageFileType.Dds);
        using var stop = new CancellationTokenSource();
        var registration = Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                var decoder = new TestDecoder((_, _, _) => null);
                Image.RegisterDecoder(decoder);
                Image.UnregisterDecoder(decoder);
            }
        });
        try
        {
            for (var i = 0; i < 20000; i++)
            {
                Assert.AreEqual(16, LoadedWidth(data));
            }
        }
        finally
        {
            stop.Cancel();
            registration.Wait();
        }
    }

    [TestMethod]
    public void RegisterEncoder_CustomFileTypes_PassesFileType()
    {
        var encoder = new TestEncoder(new ImageFileType("CustomA"), new ImageFileType("CustomB"));
        Image.RegisterEncoder(encoder);
        try
        {
            // Separately created values with the same ID are equal
            Assert.AreEqual("CustomA", System.Text.Encoding.UTF8.GetString(Encode(new ImageFileType("CustomA"))));
            Assert.AreEqual("CustomB", System.Text.Encoding.UTF8.GetString(Encode(new ImageFileType("CustomB"))));
        }
        finally
        {
            Assert.IsTrue(Image.UnregisterEncoder(encoder));
        }
        Assert.IsFalse(Image.UnregisterEncoder(encoder));
        Assert.ThrowsExactly<NotSupportedException>(() => Encode(new ImageFileType("CustomA")));
    }

    [TestMethod]
    [DataRow("Png")]
    [DataRow("Dds")]
    public void RegisterEncoder_OverridesBuiltInEncoder_UntilUnregistered(string fileTypeId)
    {
        var fileType = new ImageFileType(fileTypeId);
        var data = Encode(fileType);
        var encoder = new TestEncoder(fileType);
        Image.RegisterEncoder(encoder);
        try
        {
            Assert.AreEqual(fileTypeId, System.Text.Encoding.UTF8.GetString(Encode(fileType)));
            Assert.AreEqual(16, LoadedWidth(data));
        }
        finally
        {
            Assert.IsTrue(Image.UnregisterEncoder(encoder));
        }
        Assert.AreSequenceEqual(data, Encode(fileType));
    }

    [TestMethod]
    public void Register_InvalidArguments_Throws()
    {
        Assert.ThrowsExactly<ArgumentNullException>(() => Image.RegisterDecoder(null!));
        Assert.ThrowsExactly<ArgumentNullException>(() => Image.UnregisterDecoder(null!));
        Assert.ThrowsExactly<ArgumentNullException>(() => Image.RegisterEncoder(null!));
        Assert.ThrowsExactly<ArgumentNullException>(() => Image.UnregisterEncoder(null!));
        Assert.ThrowsExactly<ArgumentException>(() => Image.RegisterEncoder(new TestEncoder()));
        Assert.ThrowsExactly<ArgumentException>(() => new ImageFileType(" "));
    }

    [TestMethod]
    public void Load_NotTiff_DoesNotWriteToConsole()
    {
        var tga = Encode(ImageFileType.Tga);
        var previous = Console.Error;
        using var error = new StringWriter();
        Console.SetError(error);
        try
        {
            Assert.AreEqual(16, LoadedWidth(tga));
        }
        finally
        {
            Console.SetError(previous);
        }
        Assert.AreEqual("", error.ToString());
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void Load_Stream_ReadsFromCurrentPosition(bool canSeek)
    {
        var png = Encode(ImageFileType.Png);
        byte[] data = [1, 2, 3, .. png];
        using Stream stream = canSeek ? new MemoryStream(data) : new ForwardOnlyStream(data);
        stream.ReadExactly(new byte[3]);
        using var image = Image.Load(stream);
        Assert.AreEqual(16, image?.Description.Width);
    }

    [TestMethod]
    public void Save_ExistingFile_IsReplaced()
    {
        var file = Path.GetTempFileName();
        try
        {
            using var large = NewImage(64);
            using var small = NewImage(16);
            large.Save(file, ImageFileType.Tga);
            small.Save(file, ImageFileType.Tga);
            Assert.AreSequenceEqual(Encode(ImageFileType.Tga), File.ReadAllBytes(file));
        }
        finally
        {
            File.Delete(file);
        }
    }

    [TestMethod]
    [DataRow("Gif", 16, Format.RGBA_UN8, DisplayName = "No encoder")]
    [DataRow("Png", 16, Format.BC7_RGBA, DisplayName = "Unsupported PNG pixel format")]
    [DataRow("Tga", 16, Format.RGBA_F32, DisplayName = "Unsupported TGA pixel format")]
    [DataRow("Bmp", 16, Format.RGBA_F32, DisplayName = "Unsupported BMP pixel format")]
    [DataRow("Tiff", 16, Format.BC7_RGBA, DisplayName = "Unsupported TIFF pixel format")]
    [DataRow("Webp", 17000, Format.RGBA_UN8, DisplayName = "Too large for WebP")]
    [DataRow("Jpg", 70000, Format.RGBA_UN8, DisplayName = "Too large for JPG")]
    public void Save_Fails_KeepsExistingFile(string fileTypeId, int width, Format format)
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var file = Path.Join(directory.FullName, "image");
            byte[] existing = [1, 2, 3];
            File.WriteAllBytes(file, existing);
            using var image = Image.New2D(width, 16, 1, format);
            Assert.Throws<Exception>(() => image.Save(file, new ImageFileType(fileTypeId)));
            Assert.AreSequenceEqual(existing, File.ReadAllBytes(file));
            Assert.HasCount(1, directory.GetFiles(), "A temporary file was left behind");
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [TestMethod]
    public void IsDecodableSize_UsesBytesPerPixel()
    {
        Assert.IsTrue(Image.IsDecodableSize(11000, 11000));
        Assert.IsFalse(Image.IsDecodableSize(11000, 11000, bytesPerPixel: 16));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => Image.IsDecodableSize(1, 1, 0));
    }
}
