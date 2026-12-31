using Vortice.Vulkan;

namespace HelixToolkit.Nex.Tests.Vulkan;

[TestClass]
public class SpirvDiskCacheTests
{
    private const string Device = "device";
    private const string Source = "#version 460\nvoid main() {}";
    private const VkShaderStageFlags Stage = VkShaderStageFlags.Vertex;
    private static readonly uint[] _code = [0x07230203, 1, 2, 3];

    private string _directory = string.Empty;

    [TestInitialize]
    public void Initialize() =>
        _directory = Directory.CreateTempSubdirectory("HxShaderCache").FullName;

    [TestCleanup]
    public void Cleanup() => Directory.Delete(_directory, recursive: true);

    private SpirvDiskCache Open(
        string device = Device,
        long maxBytes = SpirvDiskCache.DefaultMaxBytes
    )
    {
        var cache = SpirvDiskCache.Open(_directory, device, maxBytes);
        Assert.IsNotNull(cache);
        return cache;
    }

    private string[] GetEntries() =>
        Directory.GetFiles(_directory, "*" + SpirvDiskCache.FileExtension);

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow(" ")]
    public void Open_WithoutDirectory_IsDisabled(string? directory) =>
        Assert.IsNull(SpirvDiskCache.Open(directory, Device));

    [TestMethod]
    public void Open_UnusableDirectory_IsDisabled()
    {
        var file = Path.Join(_directory, "file");
        File.WriteAllText(file, string.Empty);
        Assert.IsNull(SpirvDiskCache.Open(file, Device));
    }

    [TestMethod]
    public void Store_IsLoadedByTheNextInstance()
    {
        var cache = Open();
        var key = cache.GetKey(Stage, Source, null);
        Assert.IsFalse(cache.TryLoad(key, out _));
        cache.Store(key, _code);

        var next = Open();
        Assert.IsTrue(next.TryLoad(next.GetKey(Stage, Source, []), out var loaded));
        CollectionAssert.AreEqual(_code, loaded);
        Assert.HasCount(1, Directory.GetFiles(_directory));
    }

    [TestMethod]
    public void Key_CoversAllInputs()
    {
        var cache = Open();
        ShaderDefine a = new("A", "1");
        ShaderDefine b = new("B", "1");
        string[] keys =
        [
            cache.GetKey(Stage, Source, null),
            cache.GetKey(Stage, Source + " ", null),
            cache.GetKey(VkShaderStageFlags.Fragment, Source, null),
            cache.GetKey(Stage, Source, [a]),
            cache.GetKey(Stage, Source, [new("A", "2")]),
            cache.GetKey(Stage, Source, [a, b]),
            cache.GetKey(Stage, Source, [b, a]),
            // The same text, but not in the same place
            cache.GetKey(Stage, Source + a, null),
            cache.GetKey(Stage, Source + a, [b]),
            cache.GetKey(Stage, Source, [new("A", "1" + b)]),
            Open("other device").GetKey(Stage, Source, null),
        ];
        Assert.HasCount(keys.Length, keys.Distinct().ToArray());
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(10)]
    [DataRow(-1)]
    [DataRow(-4)]
    public void TruncatedEntry_IsNotLoaded(int length)
    {
        var cache = Open();
        var key = cache.GetKey(Stage, Source, null);
        cache.Store(key, _code);
        var path = GetEntries().Single();
        var file = File.ReadAllBytes(path);
        File.WriteAllBytes(path, file[..(length < 0 ? file.Length + length : length)]);

        Assert.IsFalse(cache.TryLoad(key, out _));

        // Repaired by the next compilation
        cache.Store(key, _code);
        Assert.IsTrue(cache.TryLoad(key, out _));
    }

    [TestMethod]
    public void ModifiedEntry_IsNotLoaded()
    {
        var cache = Open();
        var key = cache.GetKey(Stage, Source, null);
        cache.Store(key, _code);
        var path = GetEntries().Single();
        var original = File.ReadAllBytes(path);
        for (var i = 0; i < original.Length; ++i)
        {
            var file = original.ToArray();
            file[i] ^= 1;
            File.WriteAllBytes(path, file);
            Assert.IsFalse(cache.TryLoad(key, out _), $"Byte {i}");
        }
    }

    [TestMethod]
    public void RenamedEntry_IsNotLoaded()
    {
        var cache = Open();
        var key = cache.GetKey(Stage, Source, null);
        var other = cache.GetKey(VkShaderStageFlags.Fragment, Source, null);
        cache.Store(key, _code);
        var path = GetEntries().Single();
        File.Move(path, path.Replace(key, other));
        Assert.IsFalse(cache.TryLoad(other, out _));
    }

    [TestMethod]
    public void Store_AfterDirectoryWasDeleted_CreatesItAgain()
    {
        var cache = Open();
        var key = cache.GetKey(Stage, Source, null);
        Directory.Delete(_directory, recursive: true);
        cache.Store(key, _code);
        Assert.IsTrue(cache.TryLoad(key, out _));
    }

    [TestMethod]
    public void Store_Failing_IsIgnored()
    {
        var cache = Open();
        var key = cache.GetKey(Stage, Source, null);
        // A file in place of the directory
        Directory.Delete(_directory);
        File.WriteAllText(_directory, string.Empty);
        try
        {
            cache.Store(key, _code);
            Assert.IsFalse(cache.TryLoad(key, out _));
        }
        finally
        {
            File.Delete(_directory);
            Directory.CreateDirectory(_directory);
        }
    }

    [TestMethod]
    public void Trim_DeletesLeastRecentlyUsedEntries_AndNoOtherFiles()
    {
        var cache = Open();
        var keys = Enumerable
            .Range(0, 4)
            .Select(i => cache.GetKey(Stage, Source + i, null))
            .ToArray();
        for (var i = 0; i < keys.Length; ++i)
        {
            cache.Store(keys[i], _code);
            File.SetLastWriteTimeUtc(
                Path.Join(_directory, keys[i] + SpirvDiskCache.FileExtension),
                DateTime.UtcNow.AddDays(i - 10)
            );
        }
        var size = new FileInfo(GetEntries()[0]).Length;
        var foreign = Path.Join(_directory, "mine.spv");
        File.WriteAllBytes(foreign, new byte[1000]);
        File.SetLastWriteTimeUtc(foreign, DateTime.UtcNow.AddYears(-1));

        // Using the oldest entry keeps it
        Assert.IsTrue(cache.TryLoad(keys[0], out _));

        // Three quarters of the limit are left: two entries
        var small = Open(maxBytes: size * 3);
        Assert.IsTrue(small.TryLoad(keys[0], out _));
        Assert.IsFalse(small.TryLoad(keys[1], out _));
        Assert.IsFalse(small.TryLoad(keys[2], out _));
        Assert.IsTrue(small.TryLoad(keys[3], out _));
        Assert.IsTrue(File.Exists(foreign));

        // Also applies while running
        for (var i = 0; i < 20; ++i)
        {
            small.Store(small.GetKey(Stage, Source + "new" + i, null), _code);
            Assert.IsLessThanOrEqualTo(3, GetEntries().Length);
        }
    }

    [TestMethod]
    public void ConcurrentUse_LoadsOnlyCompleteEntries()
    {
        var code = Enumerable.Range(0, 20_000).Select(i => (uint)i).ToArray();
        SpirvDiskCache[] caches = [Open(), Open()];
        var key = caches[0].GetKey(Stage, Source, null);
        Parallel.For(
            0,
            200,
            i =>
            {
                var cache = caches[i % 2];
                if (cache.TryLoad(key, out var loaded))
                {
                    CollectionAssert.AreEqual(code, loaded);
                }
                if (i % 5 == 0)
                {
                    cache.Store(key, code);
                }
            }
        );
        Assert.IsTrue(caches[0].TryLoad(key, out _));
        Assert.HasCount(1, Directory.GetFiles(_directory));
    }

    [TestMethod]
    [TestCategory("GPURequired")]
    public void Context_CompilesOnlyChangedShaders()
    {
        const string Vertex = "void main() { gl_Position = vec4(0.0); }";
        CreateModule(Vertex);
        var entry = GetEntries().Single();
        var time = DateTime.UtcNow.AddHours(-1);
        File.SetLastWriteTimeUtc(entry, time);

        // Not compiled, which would write the entry again
        CreateModule(Vertex);
        Assert.AreEqual(entry, GetEntries().Single());
        Assert.AreEqual(time, File.GetLastWriteTimeUtc(entry));

        CreateModule(Vertex.Replace("0.0", "1.0"));
        Assert.HasCount(2, GetEntries());

        // A damaged entry is compiled again
        File.WriteAllBytes(entry, [1, 2, 3]);
        CreateModule(Vertex);
        Assert.IsGreaterThan(3, new FileInfo(entry).Length);

        void CreateModule(string source)
        {
            using var context = VulkanBuilder.CreateHeadless(
                new VulkanContextConfig
                {
                    TerminateOnValidationError = true,
                    ShaderCacheDirectory = _directory,
                }
            );
            using var module = context.CreateShaderModuleGlsl(source, ShaderStage.Vertex);
            Assert.IsTrue(module.Valid);
        }
    }
}
