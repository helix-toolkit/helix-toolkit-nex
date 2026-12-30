using HelixToolkit.Nex.Graphics;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace HelixToolkit.Nex.Textures.Tests;

/// <summary>
/// Tests for images whose codec package is not registered. They change global state, so they must not run
/// in parallel with other tests.
/// </summary>
[TestClass]
[DoNotParallelize]
public class CodecPackageTests
{
    private static byte[] Encode(string fileTypeId)
    {
        if (fileTypeId == "Gif")
        {
            // GIF files can only be loaded
            return [.. "GIF89a"u8, .. new byte[32]];
        }
        using var image = Image.New2D(8, 8, 1, Format.RGBA_UN8);
        using var stream = new MemoryStream();
        image.Save(stream, new ImageFileType(fileTypeId));
        return stream.ToArray();
    }

    private static void WithoutCodecPackages(Action action)
    {
        Assert.IsTrue(Image.UnregisterDecoder(SkiaSharpCodec.Instance));
        Assert.IsTrue(Image.UnregisterEncoder(SkiaSharpCodec.Instance));
        Assert.IsTrue(Image.UnregisterDecoder(TiffCodec.Instance));
        Assert.IsTrue(Image.UnregisterEncoder(TiffCodec.Instance));
        try
        {
            action();
        }
        finally
        {
            SkiaSharpCodec.Register();
            TiffCodec.Register();
        }
    }

    [TestMethod]
    [DataRow("Png", "SkiaSharp")]
    [DataRow("Jpg", "SkiaSharp")]
    [DataRow("Webp", "SkiaSharp")]
    [DataRow("Bmp", "SkiaSharp")]
    [DataRow("Gif", "SkiaSharp")]
    [DataRow("Tiff", "Tiff")]
    public void Load_CodecNotRegistered_ErrorNamesPackage(string fileTypeId, string package)
    {
        var data = Encode(fileTypeId);
        var file = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(file, data);
            WithoutCodecPackages(() =>
            {
                Assert.IsNull(Image.Load(data));

                using var stream = new MemoryStream(data);
                var error = Assert.ThrowsExactly<InvalidOperationException>(() => Image.LoadOrThrow(stream));
                Assert.Contains($"{fileTypeId} image", error.Message);
                Assert.Contains($"HelixToolkit.Nex.Textures.{package} package", error.Message);
                Assert.Contains($"{package}Codec.Register()", error.Message);

                error = Assert.ThrowsExactly<InvalidOperationException>(() => Image.LoadOrThrow(file));
                Assert.Contains(file, error.Message);
                Assert.Contains($"{package}Codec.Register()", error.Message);
            });
        }
        finally
        {
            File.Delete(file);
        }
    }

    [TestMethod]
    [DataRow("Png", "SkiaSharpCodec.Register()")]
    [DataRow("Tiff", "TiffCodec.Register()")]
    public void Save_CodecNotRegistered_ErrorNamesPackage(string fileTypeId, string hint)
    {
        WithoutCodecPackages(() =>
        {
            var error = Assert.ThrowsExactly<NotSupportedException>(() => Encode(fileTypeId));
            Assert.Contains(hint, error.Message);
        });
    }

    [TestMethod]
    [DataRow("Dds")]
    [DataRow("Tga")]
    public void BuiltInFormats_DoNotNeedCodecPackage(string fileTypeId)
    {
        WithoutCodecPackages(() =>
        {
            using var stream = new MemoryStream(Encode(fileTypeId));
            using var image = Image.LoadOrThrow(stream);
            Assert.AreEqual(8, image.Description.Width);
        });
    }

    [TestMethod]
    [DataRow("Png")]
    [DataRow("Jpg")]
    [DataRow("Webp")]
    [DataRow("Bmp")]
    [DataRow("Gif")]
    [DataRow("Tiff")]
    public void LoadOrThrow_DamagedImage_DoesNotNamePackage(string fileTypeId)
    {
        // Only the signature is left
        using var stream = new MemoryStream(Encode(fileTypeId)[..12]);
        var error = Assert.ThrowsExactly<InvalidOperationException>(() => Image.LoadOrThrow(stream));
        Assert.Contains($"{fileTypeId} image", error.Message);
        Assert.Contains("damaged", error.Message);
        Assert.DoesNotContain("Register()", error.Message);
    }

    [TestMethod]
    [DataRow("Png")]
    [DataRow("Jpg")]
    [DataRow("Webp")]
    [DataRow("Bmp")]
    [DataRow("Gif")]
    [DataRow("Tiff")]
    public void Load_CodecNotRegistered_LogsOnlyTheHint(string fileTypeId)
    {
        var data = Encode(fileTypeId);
        var previous = LogManager.Factory;
        var logs = new ListLoggerFactory();
        LogManager.Factory = logs;
        try
        {
            WithoutCodecPackages(() => Assert.IsNull(Image.Load(data)));
        }
        finally
        {
            LogManager.Factory = previous;
        }
        Assert.HasCount(1, logs.Messages, string.Join("\n", logs.Messages));
        Assert.Contains("Register()", logs.Messages[0]);
    }

    [TestMethod]
    public void OmrTextureCombiner_CodecNotRegistered_ErrorNamesPackage()
    {
        var file = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(file, Encode("Png"));
            WithoutCodecPackages(() =>
            {
                var error = Assert.ThrowsExactly<FileLoadException>(() =>
                    new OmrTextureCombiner().WithOcclusion(file, ChannelComponent.R)
                );
                Assert.Contains("SkiaSharpCodec.Register()", error.Message);
                Assert.AreEqual(file, error.FileName);
            });
        }
        finally
        {
            File.Delete(file);
        }
    }

    private sealed class ListLoggerFactory : ILoggerFactory, ILogger
    {
        public List<string> Messages { get; } = [];

        public ILogger CreateLogger(string categoryName) => this;

        public void AddProvider(ILoggerProvider provider) { }

        public void Dispose() { }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        ) => Messages.Add(formatter(state, exception));
    }

    [TestMethod]
    public void LoadOrThrow_UnknownData_DoesNotNamePackage()
    {
        using var stream = new MemoryStream(new byte[64]);
        var error = Assert.ThrowsExactly<InvalidOperationException>(() => Image.LoadOrThrow(stream));
        Assert.DoesNotContain("Register()", error.Message);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void Register_AnyOrder_LoadsAllFormats(bool tiffFirst)
    {
        string[] fileTypes = ["Dds", "Png", "Jpg", "Webp", "Bmp", "Tiff", "Tga"];
        var files = fileTypes.Select(Encode).ToArray();
        WithoutCodecPackages(() =>
        {
            if (tiffFirst)
            {
                TiffCodec.Register();
            }
            SkiaSharpCodec.Register();
            TiffCodec.Register();
            foreach (var file in files)
            {
                using var image = Image.Load(file);
                Assert.AreEqual(8, image?.Description.Width);
            }
        });
    }
}
