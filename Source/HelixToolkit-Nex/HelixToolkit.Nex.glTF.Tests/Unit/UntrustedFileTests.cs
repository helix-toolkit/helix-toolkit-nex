using System.Text;
using HelixToolkit.Nex.glTF.Internal;

namespace HelixToolkit.Nex.glTF.Tests.Unit;

/// <summary>
/// Malicious or corrupted files must be rejected with a diagnostic instead of reading files outside
/// the model directory, allocating memory the file cannot back, or overflowing the stack.
/// </summary>
[TestClass]
public class UntrustedFileTests
{
    private string _directory = null!;

    [TestInitialize]
    public void Setup()
    {
        _directory = Path.Join(Path.GetTempPath(), $"untrusted_{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Join(_directory, "model"));
    }

    [TestCleanup]
    public void Cleanup()
    {
        Directory.Delete(_directory, true);
    }

    private string WriteModel(string name, byte[] content)
    {
        var path = Path.Join(_directory, "model", name);
        File.WriteAllBytes(path, content);
        return path;
    }

    // ---- External files ----

    [TestMethod]
    [DataRow("../secret.bin")]
    [DataRow("%2e%2e/secret.bin")]
    [DataRow("..%2Fsecret.bin")]
    [DataRow("sub/../../secret.bin")]
    [DataRow("../model-other/secret.bin")]
    public async Task Import_BufferOutsideDirectory_IsRejected(string uri)
    {
        File.WriteAllBytes(Path.Join(_directory, "secret.bin"), new byte[4]);
        var path = WriteModel(
            "a.gltf",
            Encoding.UTF8.GetBytes(
                $$"""{"asset":{"version":"2.0"},"buffers":[{"byteLength":4,"uri":"{{uri}}"}]}"""
            )
        );

        AssertError(new Importer().Import(path, null!), "outside the directory");
        AssertError(await new Importer().ImportAsync(path, null!), "outside the directory");
    }

    private static void AssertError(ImportResult result, string message)
    {
        Assert.IsFalse(result.Success);
        Assert.IsTrue(
            result.Diagnostics.Any(d =>
                d.Severity == DiagnosticSeverity.Error && d.Message.Contains(message)
            ),
            string.Join("; ", result.Diagnostics.Select(d => d.Message))
        );
    }

    [TestMethod]
    public void ResolveUri_AllowsOnlyFilesBelowTheDirectory()
    {
        var root = Path.Join(_directory, "model");
        bool Resolve(string uri, bool allowOutside, out string? path) =>
            ExternalUriResolver.TryResolve(root, uri, allowOutside, out path, out _);

        Assert.IsTrue(Resolve("a%20b.bin", false, out var resolved));
        Assert.AreEqual(Path.Join(root, "a b.bin"), resolved);
        Assert.IsTrue(Resolve("sub/../c.bin", false, out resolved));
        Assert.AreEqual(Path.Join(root, "c.bin"), resolved);
        Assert.IsTrue(Resolve("..name.bin", false, out _));

        // The same prefix does not make it the same directory
        Assert.IsFalse(Resolve("../model2/c.bin", false, out _));
        Assert.IsFalse(Resolve(".", false, out _));
        // Absolute paths are rejected even when they point into the directory
        var absolute = Path.Join(root, "c.bin");
        Assert.IsFalse(Resolve(absolute, false, out _));
        if (OperatingSystem.IsWindows())
        {
            Assert.IsFalse(Resolve(@"\\server\share\c.bin", false, out _));
            Assert.IsFalse(Resolve("//server/share/c.bin", false, out _));
            Assert.IsFalse(Resolve("C:c.bin", false, out _));
        }
        Assert.IsFalse(Resolve("a%00.bin", true, out _));

        Assert.IsTrue(Resolve("../c.bin", true, out resolved));
        Assert.AreEqual(Path.Join(_directory, "c.bin"), resolved);
        Assert.IsTrue(Resolve(absolute, true, out resolved));
        Assert.AreEqual(absolute, resolved);
    }

    [TestMethod]
    public void ResolveUri_DriveRootIsADirectory()
    {
        var root = Path.GetPathRoot(Path.GetFullPath(_directory))!;
        Assert.IsTrue(ExternalUriResolver.TryResolve(root, "a.bin", false, out var path, out _));
        Assert.AreEqual(Path.Join(root, "a.bin"), path);
    }
}
