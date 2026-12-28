using HelixToolkit.Nex.Graphics.Mock;

namespace HelixToolkit.Nex.Material.Tests;

/// <summary>
/// Tests that the PBR pipelines are replaced only if the changed shaders can be built. They change the
/// shader directory of the process, so they cannot run next to other tests.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class MaterialReloadTests
{
    private const string Template = "Frag.psPBRTemplate.glsl";

    private readonly HashSet<string> _changed = [Template];
    private string _directory = string.Empty;
    private IDisposable? _scope;
    private MockContext? _context;
    private PBRMaterialPropertyManager? _properties;
    private PBRMaterialManager? _manager;

    [TestInitialize]
    public void Initialize()
    {
        _directory = Directory.CreateTempSubdirectory("HxShaders").FullName;
        Directory.CreateDirectory(Path.Combine(_directory, "Frag"));
        _scope = ShaderSources.UseDirectory(_directory);
        _context = new MockContext();
        _context.Initialize();
        _properties = new PBRMaterialPropertyManager();
        _manager = new PBRMaterialManager(_context, _properties);
        _manager.CreatePBRMaterialsFromRegistry();
    }

    [TestCleanup]
    public void Cleanup()
    {
        _manager?.Dispose();
        _properties?.Dispose();
        _context?.Dispose();
        _scope?.Dispose();
        Directory.Delete(_directory, recursive: true);
    }

    private void WriteTemplate(string prefix)
    {
        var path = Path.Combine(_directory, "Frag", "psPBRTemplate.glsl");
        File.Delete(path); // Read the embedded one
        File.WriteAllText(path, prefix + GlslUtils.GetEmbeddedGlslShader("Frag/psPBRTemplate.glsl"));
        // Done by ShaderHotReload
        ShaderCompiler.GlobalCache.Clear();
    }

    private RenderPipelineHandle[] GetPipelines() =>
        [
            .. PBRMaterialTypeRegistry
                .GetAllRegistrations()
                .OrderBy(r => (uint)r.TypeId)
                .Select(r => _manager!.GetMaterialPipeline(r.TypeId, MaterialPassType.Opaque)),
        ];

    [TestMethod]
    public void ChangedShader_ReplacesThePipelinesOfAllMaterials()
    {
        var before = GetPipelines();
        WriteTemplate("// edited\n");

        Assert.AreEqual(ShaderReloadResult.Reloaded, _manager!.ReloadShaders(_changed));

        var after = GetPipelines();
        for (var i = 0; i < before.Length; ++i)
        {
            Assert.IsTrue(after[i].Valid);
            Assert.AreNotEqual(before[i], after[i]);
        }
    }

    [TestMethod]
    public void BrokenShader_KeepsThePipelines_UntilItIsFixed()
    {
        var before = GetPipelines();

        WriteTemplate("#include \"HxHeaders/Missing.glsl\"\n");
        Assert.AreEqual(ShaderReloadResult.Failed, _manager!.ReloadShaders(_changed));
        CollectionAssert.AreEqual(before, GetPipelines());

        WriteTemplate("// fixed\n");
        Assert.AreEqual(ShaderReloadResult.Reloaded, _manager.ReloadShaders(_changed));
        CollectionAssert.AreNotEqual(before, GetPipelines());
    }

    [TestMethod]
    public void UnusedFile_DoesNotRebuildAnything()
    {
        var before = GetPipelines();
        var result = _manager!.ReloadShaders(new HashSet<string> { "Frag.psBloom.glsl" });

        Assert.AreEqual(ShaderReloadResult.Unaffected, result);
        CollectionAssert.AreEqual(before, GetPipelines());
    }
}
