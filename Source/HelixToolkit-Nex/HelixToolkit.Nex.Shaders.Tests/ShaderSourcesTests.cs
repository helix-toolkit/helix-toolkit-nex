namespace HelixToolkit.Nex.Shaders.Tests;

/// <summary>
/// Tests reading the shaders from a source directory, and which files a pipeline is rebuilt for. They
/// change the source directory of the process, so they cannot run next to other tests.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class ShaderSourcesTests
{
    private const string UserShader = """
        #include "HxHeaders/First.glsl"
        void main() {}
        """;

    private string _directory = string.Empty;

    [TestInitialize]
    public void Initialize()
    {
        _directory = Directory.CreateTempSubdirectory("HxShaders").FullName;
        Write("HxHeaders/First.glsl", "#include \"HxHeaders/Second.glsl\"\n");
        Write("HxHeaders/Second.glsl", "float version1() { return 1.0; }\n");
    }

    [TestCleanup]
    public void Cleanup() => Directory.Delete(_directory, recursive: true);

    private void Write(string file, string content)
    {
        var path = Path.Combine(_directory, file);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private static HashSet<string> Files(params string[] names) => [.. names];

    [TestMethod]
    public void UseDirectory_OverridesEmbeddedFiles_UntilDisposed()
    {
        const string file = "Vert/vsFullScreenQuad.glsl";
        var embedded = GlslUtils.GetEmbeddedGlslShader(file);
        Write(file, "// edited");

        using (ShaderSources.UseDirectory(_directory))
        {
            Assert.AreEqual("// edited", GlslUtils.GetEmbeddedGlslShader(file));
            // Not in the directory
            Assert.IsNotEmpty(GlslUtils.GetEmbeddedGlslShader("Frag/psToneGamma.glsl"));
        }

        Assert.AreEqual(embedded, GlslUtils.GetEmbeddedGlslShader(file));
    }

    [TestMethod]
    public void Tracker_ReloadsForNestedIncludes_AlsoIfTheShaderWasCached()
    {
        using var scope = ShaderSources.UseDirectory(_directory);
        var compiler = new ShaderCompiler();
        bool Build() => compiler.CompileFragmentShader(UserShader).Success;
        var first = new ShaderDependencyTracker();
        var second = new ShaderDependencyTracker();

        Assert.IsTrue(first.Track(Build));
        Assert.IsTrue(second.Track(Build)); // From the cache

        foreach (var tracker in new[] { first, second })
        {
            Assert.IsTrue(tracker.Files.SetEquals(["HxHeaders.First.glsl", "HxHeaders.Second.glsl"]));
            Assert.AreEqual(
                ShaderReloadResult.Reloaded,
                tracker.Reload("Test", Files("HxHeaders.Second.glsl"), Build)
            );
            Assert.AreEqual(
                ShaderReloadResult.Unaffected,
                tracker.Reload("Test", Files("HxHeaders.Other.glsl"), Build)
            );
        }
    }

    [TestMethod]
    public void Tracker_KeepsAllFiles_WhenTheReloadFails()
    {
        using var scope = ShaderSources.UseDirectory(_directory);
        var compiler = new ShaderCompiler(useGlobalCache: false);
        bool Build() => compiler.CompileFragmentShader(UserShader).Success;
        var tracker = new ShaderDependencyTracker();
        tracker.Track(Build);

        // The second file is not reached anymore, and the missing one does not exist yet
        Write("HxHeaders/First.glsl", "#include \"HxHeaders/Missing.glsl\"\n");
        Assert.AreEqual(
            ShaderReloadResult.Failed,
            tracker.Reload("Test", Files("HxHeaders.First.glsl"), Build)
        );
        Assert.Contains("HxHeaders.Second.glsl", tracker.Files);

        Write("HxHeaders/Missing.glsl", "\n");
        Assert.AreEqual(
            ShaderReloadResult.Reloaded,
            tracker.Reload("Test", Files("HxHeaders.Missing.glsl"), Build)
        );
        Assert.DoesNotContain("HxHeaders.Second.glsl", tracker.Files);
    }

    [TestMethod]
    public void Tracker_ReportsAnException_AsFailure()
    {
        using var scope = ShaderSources.UseDirectory(_directory);
        var tracker = new ShaderDependencyTracker();
        tracker.Track(() => GlslUtils.GetEmbeddedGlslShader("HxHeaders/Second.glsl"));

        var result = tracker.Reload(
            "Test",
            Files("HxHeaders.Second.glsl"),
            () => throw new InvalidOperationException("Simulated failure.")
        );

        Assert.AreEqual(ShaderReloadResult.Failed, result);
    }

    [TestMethod]
    public void HasGeneratedStructChanges_IgnoresCommentsAndFormatting()
    {
        const string name = "HxHeaders.MeshDraw.glsl";
        const string annotation = "\n@code_gen\n";
        var source = GlslUtils.GetEmbeddedGlslShader(name).ReplaceLineEndings("\n");
        using var scope = ShaderSources.UseDirectory(_directory);

        Write("HxHeaders/MeshDraw.glsl", source.Replace(";\n", " ;  // comment\n\n"));
        Assert.IsFalse(ShaderSources.HasGeneratedStructChanges(name));

        var body = source.IndexOf('{', source.IndexOf(annotation, StringComparison.Ordinal));
        Write("HxHeaders/MeshDraw.glsl", source.Insert(body + 1, "\n    uint added;"));
        Assert.IsTrue(ShaderSources.HasGeneratedStructChanges(name));
    }

    [TestMethod]
    public void Watcher_ReportsWritesAndReplacedFiles()
    {
        using var watcher = new ShaderSourceWatcher(_directory);
        Assert.IsFalse(watcher.TryTakeChanges(out _));

        Write("HxHeaders/First.glsl", "// written");
        // Many editors write a temporary file and move it over the original one
        Write("HxHeaders/Second.tmp", "// replaced");
        File.Move(
            Path.Combine(_directory, "HxHeaders/Second.tmp"),
            Path.Combine(_directory, "HxHeaders/Second.glsl"),
            overwrite: true
        );

        IReadOnlySet<string>? changes = null;
        Assert.IsTrue(
            SpinWait.SpinUntil(() => watcher.TryTakeChanges(out changes), TimeSpan.FromSeconds(10))
        );
        Assert.IsTrue(changes!.SetEquals(["HxHeaders.First.glsl", "HxHeaders.Second.glsl"]));
        Assert.IsFalse(watcher.TryTakeChanges(out _));
    }

    [TestMethod]
    public void Watcher_IgnoresOtherFiles_AndReportsDeletedOnes()
    {
        using var watcher = new ShaderSourceWatcher(_directory);

        Write("HxHeaders/Notes.txt", "not a shader");
        Write("Root.glsl", "// not in a folder");
        Write("HxHeaders/Nested/File.glsl", "// too deep");
        File.Delete(Path.Combine(_directory, "HxHeaders/Second.glsl"));

        IReadOnlySet<string>? changes = null;
        Assert.IsTrue(
            SpinWait.SpinUntil(() => watcher.TryTakeChanges(out changes), TimeSpan.FromSeconds(10))
        );
        Assert.AreEqual("HxHeaders.Second.glsl", string.Join(", ", changes!));
    }

    [TestMethod]
    public void Watcher_ReportsRetriedFilesAgain()
    {
        using var watcher = new ShaderSourceWatcher(_directory);

        watcher.Retry(["HxHeaders.First.glsl"]);

        IReadOnlySet<string>? changes = null;
        Assert.IsTrue(
            SpinWait.SpinUntil(() => watcher.TryTakeChanges(out changes), TimeSpan.FromSeconds(10))
        );
        Assert.AreEqual("HxHeaders.First.glsl", string.Join(", ", changes!));
        Assert.IsFalse(watcher.TryTakeChanges(out _));
    }

    [TestMethod]
    public void Watcher_SurvivesTheDeletionOfItsDirectory()
    {
        var directory = Path.Combine(_directory, "Watched");
        Write("Watched/Frag/First.glsl", "// deleted");
        using var watcher = new ShaderSourceWatcher(directory);

        Directory.Delete(directory, recursive: true);

        // An exception on the thread of the watcher would end the test process
        Thread.Sleep(1000);
    }

    [TestMethod]
    public void IsReadable_IsFalse_WhileTheFileIsLocked()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("File locks are only mandatory on Windows.");
        }
        const string name = "HxHeaders.First.glsl";
        using var scope = ShaderSources.UseDirectory(_directory);
        var path = Path.Combine(_directory, "HxHeaders/First.glsl");
        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.IsFalse(ShaderSources.IsReadable(name));
        }
        Assert.IsTrue(ShaderSources.IsReadable(name));
        Assert.IsTrue(ShaderSources.IsReadable("HxHeaders.Missing.glsl"));
    }

    [TestMethod]
    public void UseDirectory_LatestScopeWins_InAnyDisposeOrder()
    {
        var other = Directory.CreateDirectory(Path.Combine(_directory, "Other")).FullName;
        var first = ShaderSources.UseDirectory(_directory);
        var second = ShaderSources.UseDirectory(other);
        try
        {
            Assert.AreEqual(other, ShaderSources.ActiveDirectory);
            first.Dispose();
            Assert.AreEqual(other, ShaderSources.ActiveDirectory);
        }
        finally
        {
            first.Dispose();
            second.Dispose();
        }
        Assert.IsNull(ShaderSources.ActiveDirectory);
    }

    [TestMethod]
    public void UseDirectory_Throws_IfItDoesNotExist()
    {
        Assert.ThrowsExactly<DirectoryNotFoundException>(() =>
            ShaderSources.UseDirectory(Path.Combine(_directory, "Missing"))
        );
        Assert.IsNull(ShaderSources.ActiveDirectory);
    }

    [TestMethod]
    public void FindSourceDirectory_SearchesTheParents()
    {
        var start = Directory.CreateDirectory(Path.Combine(_directory, "App/bin/Debug")).FullName;
        Assert.IsNull(ShaderSources.FindSourceDirectory(start));

        const string project = "HelixToolkit.Nex.Shaders";
        Directory.CreateDirectory(Path.Combine(_directory, project, "HxHeaders"));
        Assert.AreEqual(
            Path.Combine(_directory, project),
            ShaderSources.FindSourceDirectory(start)
        );
    }
}
