using System.Reflection;
using System.Runtime.InteropServices;
using HelixToolkit.Nex.Engine.Cameras;
using HelixToolkit.Nex.Graphics.Vulkan;
using HelixToolkit.Nex.Maths;
using HelixToolkit.Nex.Rendering;
using HelixToolkit.Nex.Rendering.ComputeNodes;
using HelixToolkit.Nex.Rendering.Gizmos;
using HelixToolkit.Nex.Rendering.PostEffects;
using HelixToolkit.Nex.Rendering.RenderNodes;
using HelixToolkit.Nex.Shaders;
using TextureHandle = HelixToolkit.Nex.Handle<HelixToolkit.Nex.Graphics.Texture>;

namespace HelixToolkit.Nex.Engine.Tests;

/// <summary>
/// Edits a copy of the shader sources while an engine uses them.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class ShaderHotReloadTests
{
    private const int ImageSize = 32;
    private const string ToneMapping = "Frag/psToneGamma.glsl";
    private const string LastStatement = "outColor = vec4(mapped, hdrColor.a);";

    private string _directory = string.Empty;

    [TestInitialize]
    public void Initialize()
    {
        var source = ShaderSources.FindSourceDirectory();
        Assert.IsNotNull(source, "The tests must run inside the repository.");
        _directory = Directory.CreateTempSubdirectory("HxShaders").FullName;
        foreach (var folder in Directory.GetDirectories(source))
        {
            var files = Directory.GetFiles(folder, "*.glsl");
            if (files.Length == 0)
            {
                continue;
            }
            var target = Directory.CreateDirectory(
                Path.Combine(_directory, Path.GetFileName(folder))
            );
            foreach (var file in files)
            {
                File.Copy(file, Path.Combine(target.FullName, Path.GetFileName(file)));
            }
        }
    }

    [TestCleanup]
    public void Cleanup() => Directory.Delete(_directory, recursive: true);

    private EngineBuilder CreateFullBuilder(IContext context, TransparentMode transparentMode) =>
        EngineBuilder
            .Create(context)
            .WithShaderHotReload(_directory)
            .WithDefaultNodes(false)
            .WithTransparent(transparentMode)
            .WithShadowMap()
            .WithCrossSection()
            .WithBillBoard()
            .WithPointCloud()
            .WithLine()
            .WithFXAA()
            .WithSMAA()
            .WithBloom()
            .WithSSAO()
            .WithFPS()
            .WithEnvironment()
            .WithSkyAtmosphere()
            .WithGizmos(new GizmoManager())
            .WithPostEffects(effects =>
            {
                effects.AddEffect(new BorderHighlightPostEffect());
                effects.AddEffect(new BoundingBoxPostEffect());
                effects.AddEffect(new CameraFrustumVisual());
                effects.AddEffect(new MorphPostEffect());
                effects.AddEffect(new SkeletonPostEffect());
                effects.AddEffect(new WireframePostEffect());
            })
            .RenderToCustomTarget(Format.RGBA_UN8);

    private string[] GetAllFiles() =>
        [
            .. Directory
                .GetFiles(_directory, "*.glsl", SearchOption.AllDirectories)
                .Select(f => $"{Path.GetFileName(Path.GetDirectoryName(f))}.{Path.GetFileName(f)}"),
        ];

    private void Edit(string file, Func<string, string> edit)
    {
        var path = Path.Combine(_directory, file);
        var source = File.ReadAllText(path);
        var edited = edit(source);
        Assert.AreNotEqual(source, edited, $"The edit of {file} has no effect.");
        File.WriteAllText(path, edited);
    }

    [TestMethod]
    public void EveryShaderFile_ReloadsItsUsers()
    {
        using var context = new MockContext();
        context.Initialize();
        using var engine = CreateFullBuilder(context, TransparentMode.WBOIT).Build();
        // Compiled on first use
        engine.ResourceManager.PointComputeManager!.GetPipeline(new("Test", "position.y += getTime();"));

        var unused = new List<string>();
        foreach (var file in GetAllFiles())
        {
            var report = engine.ShaderHotReload!.Reload(new HashSet<string> { file });
            Assert.IsTrue(report.Succeeded, $"{file} failed: {string.Join(", ", report.Failed)}");
            Assert.IsEmpty(report.LayoutChanges, file);
            if (report.Reloaded.Count == 0)
            {
                unused.Add(file);
            }
        }

        // Not included by any shader
        Assert.AreEqual(
            "Frag.SMAA_3rdParty.glsl, HxHeaders.HeaderTask.glsl",
            string.Join(", ", unused.Order(StringComparer.Ordinal))
        );
    }

    [TestMethod]
    public void MissingSourceDirectory_KeepsTheEmbeddedShaders()
    {
        using var context = new MockContext();
        context.Initialize();
        using var engine = EngineBuilder
            .Create(context)
            .WithShaderHotReload(Path.Combine(_directory, "Missing"))
            .WithDefaultNodes(false)
            .Build();

        Assert.IsNull(engine.ShaderHotReload);
        Assert.IsNull(ShaderSources.ActiveDirectory);
    }

    [TestMethod]
    public void Reload_RaisesReloaded_OnlyForUsersOfTheFile()
    {
        using var context = new MockContext();
        context.Initialize();
        using var engine = CreateHotReloadEngine(context);
        var hotReload = engine.ShaderHotReload!;
        var raised = new List<ShaderReloadReport>();
        hotReload.Reloaded += raised.Add;
        Assert.IsNull(hotReload.LastReport);

        var report = hotReload.Reload(new HashSet<string> { "Frag.psToneGamma.glsl" });
        Assert.AreEqual(nameof(ToneMappingNode), string.Join(", ", report.Reloaded));
        Assert.AreSame(report, hotReload.LastReport);

        var unused = hotReload.Reload(new HashSet<string> { "Frag.Unknown.glsl" });
        Assert.IsTrue(unused.Succeeded);
        Assert.IsEmpty(unused.Reloaded);
        CollectionAssert.AreEqual(new[] { report, unused }, raised);
    }

    [TestMethod]
    public void MissingInclude_IsReportedAsFailure_UntilItIsFixed()
    {
        using var context = new MockContext();
        context.Initialize();
        using var engine = CreateHotReloadEngine(context);
        var changed = new HashSet<string> { "Frag.psToneGamma.glsl" };

        Edit(ToneMapping, s => "#include \"HxHeaders/Missing.glsl\"\n" + s);
        var report = engine.ShaderHotReload!.Reload(changed);
        Assert.IsFalse(report.Succeeded);
        Assert.AreEqual(nameof(ToneMappingNode), string.Join(", ", report.Failed));

        Edit(ToneMapping, s => s.Replace("#include \"HxHeaders/Missing.glsl\"\n", ""));
        report = engine.ShaderHotReload.Reload(changed);
        Assert.IsTrue(report.Succeeded);
        Assert.AreEqual(nameof(ToneMappingNode), string.Join(", ", report.Reloaded));
    }

    [TestMethod]
    public void ChangedStructLayout_IsReported()
    {
        using var context = new MockContext();
        context.Initialize();
        using var engine = CreateHotReloadEngine(context);

        Edit("HxHeaders/LightStruct.glsl", s =>
        {
            var body = s.IndexOf('{', s.IndexOf("struct Light", StringComparison.Ordinal));
            return s.Insert(body + 1, "\n    uint added;");
        });
        var report = engine.ShaderHotReload!.Reload(
            new HashSet<string> { "HxHeaders.LightStruct.glsl" }
        );

        Assert.AreEqual("HxHeaders.LightStruct.glsl", string.Join(", ", report.LayoutChanges));
    }

    [TestMethod]
    public void DisposedEngine_StopsUsingTheDirectory()
    {
        using var context = new MockContext();
        context.Initialize();
        using (CreateHotReloadEngine(context))
        {
            Assert.AreEqual(_directory, ShaderSources.ActiveDirectory);
        }
        Assert.IsNull(ShaderSources.ActiveDirectory);
    }

    [TestMethod]
    public void NodeWithoutReloadSupport_IsReportedAsFailure()
    {
        using var context = new MockContext();
        context.Initialize();
        using var engine = CreateHotReloadEngine(context, b => b.AddNode(new UnsupportedNode()));

        var report = engine.ShaderHotReload!.Reload(
            new HashSet<string> { "Vert.vsFullScreenQuad.glsl" }
        );

        Assert.Contains(nameof(UnsupportedNode), report.Failed);
        Assert.Contains(nameof(ToneMappingNode), report.Reloaded);
    }

    [TestMethod]
    public void LockedFile_IsReloadedOnceItCanBeRead()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("File locks are only mandatory on Windows.");
        }
        using var context = new MockContext();
        context.Initialize();
        using var engine = CreateHotReloadEngine(context);
        var hotReload = engine.ShaderHotReload!;
        Edit(ToneMapping, s => s + "\n// edited\n");

        using (
            new FileStream(
                Path.Combine(_directory, ToneMapping),
                FileMode.Open,
                FileAccess.ReadWrite,
                FileShare.None
            )
        )
        {
            for (var i = 0; i < 30; ++i)
            {
                engine.BeginFrame();
                Thread.Sleep(20);
            }
            Assert.IsNull(hotReload.LastReport);
        }

        Assert.IsTrue(
            SpinWait.SpinUntil(
                () =>
                {
                    engine.BeginFrame();
                    return hotReload.LastReport is not null;
                },
                TimeSpan.FromSeconds(10)
            )
        );
        Assert.AreEqual(nameof(ToneMappingNode), string.Join(", ", hotReload.LastReport!.Reloaded));
    }

    [TestMethod]
    public void FailedBuild_StopsUsingTheDirectory()
    {
        using var context = new MockContext();
        context.Initialize();
        Edit(ToneMapping, s => "#include \"HxHeaders/Missing.glsl\"\n" + s);

        using (HxDebug.TemporarilyDisableAsserts())
        {
            Assert.ThrowsExactly<InvalidOperationException>(() => CreateHotReloadEngine(context));
        }

        Assert.IsNull(ShaderSources.ActiveDirectory);
    }

    [TestMethod]
    public void FailingHandler_DoesNotStopTheOthers()
    {
        using var context = new MockContext();
        context.Initialize();
        using var engine = CreateHotReloadEngine(context);
        ShaderReloadReport? received = null;
        engine.ShaderHotReload!.Reloaded += _ => throw new IOException("Simulated failure.");
        engine.ShaderHotReload.Reloaded += r => received = r;

        var report = engine.ShaderHotReload.Reload(new HashSet<string> { "Frag.psToneGamma.glsl" });

        Assert.AreSame(report, received);
    }

    [TestMethod]
    public void EffectBrokenAtStartup_StartsOnceItsShaderIsFixed()
    {
        const string file = "Frag/psWireframe.glsl";
        const string error = "#include \"HxHeaders/Missing.glsl\"\n";
        using var context = new MockContext();
        context.Initialize();
        Edit(file, s => error + s);
        var effect = new WireframePostEffect();
        using var asserts = HxDebug.TemporarilyDisableAsserts();
        using var engine = CreateHotReloadEngine(
            context,
            b => b.WithPostEffects(e => e.AddEffect(effect))
        );
        Assert.IsFalse(effect.IsInitialized);
        var changed = new HashSet<string> { "Frag.psWireframe.glsl" };
        Assert.Contains(nameof(PostEffectsNode), engine.ShaderHotReload!.Reload(changed).Failed);

        Edit(file, s => s.Replace(error, ""));
        var report = engine.ShaderHotReload.Reload(changed);

        Assert.Contains(nameof(PostEffectsNode), report.Reloaded);
        Assert.IsTrue(effect.IsInitialized);
    }

    /// <summary>
    /// One shader of an owner is broken, and another one that is built earlier has changed too.
    /// </summary>
    [TestMethod]
    [DataRow("Culling", "Point/PointFrustumCull.glsl", "HxHeaders.FrustumCullingCommon.glsl")]
    [DataRow("Shadow", "Vert/vsMainTemplate.glsl", "HxHeaders.FrustumCullingCommon.glsl")]
    [DataRow("Highlight", "Vert/vsFullScreenQuad.glsl", "Frag.psHighlight.glsl")]
    public void FailedReload_ReplacesNoneOfThePipelines(string owner, string broken, string changed)
    {
        using var context = new MockContext();
        context.Initialize();
        var highlight = new BorderHighlightPostEffect();
        using var engine = CreateHotReloadEngine(
            context,
            b => b.WithShadowMap().WithPostEffects(e => e.AddEffect(highlight))
        );
        object target = owner switch
        {
            "Culling" => GetCuller(engine.GetRenderNode<FrustumCullNode>()!),
            "Shadow" => GetCuller(engine.GetRenderNode<ShadowMapNode>()!),
            _ => highlight,
        };
        var before = GetPipelines(target);
        Assert.IsGreaterThan(1, before.Length);

        Edit(broken, s => "#include \"HxHeaders/Missing.glsl\"\n" + s);
        var report = engine.ShaderHotReload!.Reload(
            new HashSet<string> { broken.Replace('/', '.'), changed }
        );

        Assert.IsFalse(report.Succeeded);
        CollectionAssert.AreEqual(before, GetPipelines(target));

        static object GetCuller(object node) =>
            node.GetType()
                .GetField("_culler", BindingFlags.NonPublic | BindingFlags.Instance)!
                .GetValue(node)!;

        static object[] GetPipelines(object target) =>
            [
                .. target
                    .GetType()
                    .GetFields(BindingFlags.NonPublic | BindingFlags.Instance)
                    .Select(f => f.GetValue(target))
                    .Where(v => v is ComputePipelineResource or RenderPipelineResource)
                    .Select(v => v!),
            ];
    }

    private Engine CreateHotReloadEngine(
        IContext context,
        Func<EngineBuilder, EngineBuilder>? configure = null
    )
    {
        var builder = EngineBuilder
            .Create(context)
            .WithShaderHotReload(_directory)
            .WithDefaultNodes(false);
        return (configure?.Invoke(builder) ?? builder)
            .RenderToCustomTarget(Format.RGBA_UN8)
            .Build();
    }

    [TestMethod]
    [TestCategory("GPURequired")]
    [TestCategory("Integration")]
    [DataRow(TransparentMode.ForwardPlus)]
    [DataRow(TransparentMode.WBOIT)]
    public void AllPipelines_CompileAgain(TransparentMode transparentMode)
    {
        using var context = CreateVulkanContext();
        using var engine = CreateFullBuilder(context, transparentMode).Build();

        var report = engine.ShaderHotReload!.Reload(new HashSet<string>(GetAllFiles()));

        Assert.IsTrue(report.Succeeded, string.Join(", ", report.Failed));
        context.WaitAll();
    }

    [TestMethod]
    [TestCategory("GPURequired")]
    [TestCategory("Integration")]
    public void SavedShader_ChangesTheImage_AndABrokenOneDoesNot()
    {
        using var context = CreateVulkanContext();
        using var view = new View(context, _directory);
        Assert.AreNotEqual((255, 0, 0), view.Render());

        // The tone mapping is a separate file
        Edit(ToneMapping, s => s.Replace(LastStatement, "outColor = vec4(1.0, 0.0, 0.0, 1.0);"));
        var report = view.WaitForReload();
        Assert.IsTrue(report.Succeeded);
        CollectionAssert.AreEqual(new[] { nameof(ToneMappingNode) }, report.Reloaded.ToArray());
        Assert.AreEqual((255, 0, 0), view.Render());

        // A syntax error is found by the GLSL compiler
        Edit(ToneMapping, s => s.Replace("vec4(1.0, 0.0, 0.0, 1.0)", "vec4(0.0, 1.0, 0.0, 1.0"));
        report = view.WaitForReload();
        CollectionAssert.AreEqual(new[] { nameof(ToneMappingNode) }, report.Failed.ToArray());
        Assert.AreEqual((255, 0, 0), view.Render());

        // Fixed
        Edit(ToneMapping, s => s.Replace("vec4(0.0, 1.0, 0.0, 1.0", "vec4(0.0, 1.0, 0.0, 1.0)"));
        Assert.IsTrue(view.WaitForReload().Succeeded);
        Assert.AreEqual((0, 255, 0), view.Render());
    }

    [TestMethod]
    [TestCategory("GPURequired")]
    [TestCategory("Integration")]
    public void BrokenHeader_KeepsAllUsersRendering()
    {
        using var context = CreateVulkanContext();
        using var view = new View(context, _directory);
        var expected = view.Render();

        Edit("HxHeaders/ForwardPlusConstants.glsl", s => s + "\nsyntax error\n");
        var report = view.WaitForReload();
        Assert.Contains("PBRMaterialManager", report.Failed);
        Assert.IsEmpty(report.Reloaded);
        Assert.AreEqual(expected, view.Render());

        Edit("HxHeaders/ForwardPlusConstants.glsl", s => s.Replace("\nsyntax error\n", "\n"));
        report = view.WaitForReload();
        Assert.IsTrue(report.Succeeded, string.Join(", ", report.Failed));
        Assert.Contains("PBRMaterialManager", report.Reloaded);
        Assert.AreEqual(expected, view.Render());
    }

    [TestMethod]
    [TestCategory("GPURequired")]
    [TestCategory("Integration")]
    public void ShaderCache_DoesNotServeOutdatedShaders()
    {
        var cache = Directory.CreateTempSubdirectory("HxShaderCache").FullName;
        try
        {
            (int R, int G, int B) original;
            using (var context = CreateVulkanContext(cache))
            using (var view = new View(context, _directory))
            {
                original = view.Render();
                Edit(
                    ToneMapping,
                    s => s.Replace(LastStatement, "outColor = vec4(0.0, 1.0, 0.0, 1.0);")
                );
                Assert.IsTrue(view.WaitForReload().Succeeded);
                Assert.AreEqual((0, 255, 0), view.Render());
            }
            var count = Directory.GetFiles(cache).Length;
            Assert.IsGreaterThan(0, count);

            // The next start uses the edited shader, and has nothing to compile
            using (var context = CreateVulkanContext(cache))
            using (var view = new View(context, _directory))
            {
                Assert.AreEqual((0, 255, 0), view.Render());
                Assert.HasCount(count, Directory.GetFiles(cache));

                // Undone: the first version is still cached
                Edit(
                    ToneMapping,
                    s => s.Replace("outColor = vec4(0.0, 1.0, 0.0, 1.0);", LastStatement)
                );
                Assert.IsTrue(view.WaitForReload().Succeeded);
                Assert.AreEqual(original, view.Render());
                Assert.HasCount(count, Directory.GetFiles(cache));
            }
        }
        finally
        {
            Directory.Delete(cache, recursive: true);
        }
    }

    private static IContext CreateVulkanContext(string? shaderCacheDirectory = null) =>
        VulkanBuilder.CreateHeadless(
            new VulkanContextConfig
            {
                TerminateOnValidationError = true,
                EnableValidation = false,
                ShaderCacheDirectory = shaderCacheDirectory,
            }
        );

    /// <summary>Loads a shader, but does not override <c>OnReloadShaders</c>.</summary>
    private sealed class UnsupportedNode : RenderNode
    {
        public override string Name => nameof(UnsupportedNode);
        public override Color4 DebugColor => new(1, 1, 1, 1);

        protected override bool OnSetup() =>
            GlslUtils.GetEmbeddedGlslShader("Vert/vsFullScreenQuad.glsl").Length > 0;

        protected override bool CanRender(in RenderResources res) => false;

        protected override void OnSetupRender(in RenderResources res) { }

        protected override void OnRender(in RenderResources res) { }

        public override void AddToGraph(RenderGraph graph) { }
    }

    /// <summary>An engine that renders an empty world to a small image.</summary>
    private sealed class View : IDisposable
    {
        private readonly IContext _context;
        private readonly Engine _engine;
        private readonly RenderContext _renderContext;
        private readonly WorldDataProvider _world;
        private readonly TextureResource _target;
        private readonly PerspectiveCamera _camera = new() { Position = new Vector3(0, 0, 5) };

        public View(IContext context, string shaderDirectory)
        {
            _context = context;
            _engine = EngineBuilder
                .Create(context)
                .WithShaderHotReload(shaderDirectory)
                .WithDefaultNodes(false)
                .RenderToCustomTarget(Format.RGBA_UN8)
                .Build();
            _renderContext = _engine.CreateRenderContext();
            _renderContext.Initialize();
            _world = _engine.CreateWorldDataProvider();
            _world.Initialize();
            _target = context.CreateRenderTarget2D(
                Format.RGBA_UN8,
                ImageSize,
                ImageSize,
                debugName: "HotReloadTarget"
            );
        }

        private void RenderFrame()
        {
            _renderContext.Update(new Size(ImageSize, ImageSize), _camera);
            _engine.BeginFrame();
            var commands = _engine.RenderOffscreen(_renderContext, _world, _target);
            _engine.Submit(commands, TextureHandle.Null);
        }

        /// <summary>Renders frames, like an application would, until a saved file is applied.</summary>
        public ShaderReloadReport WaitForReload()
        {
            var previous = _engine.ShaderHotReload!.LastReport;
            var reloaded = SpinWait.SpinUntil(
                () =>
                {
                    RenderFrame();
                    return _engine.ShaderHotReload.LastReport != previous;
                },
                TimeSpan.FromSeconds(20)
            );
            Assert.IsTrue(reloaded, "The change was not applied.");
            return _engine.ShaderHotReload.LastReport!;
        }

        /// <summary>Renders the image and returns the color of its center.</summary>
        public (int R, int G, int B) Render()
        {
            for (var i = 0; i < 3; ++i)
            {
                RenderFrame();
            }
            _context.WaitAll();
            var pixels = new byte[ImageSize * ImageSize * 4];
            var handle = GCHandle.Alloc(pixels, GCHandleType.Pinned);
            try
            {
                var result = _context.Download(
                    _target,
                    new TextureRangeDesc { Dimensions = new Dimensions(ImageSize, ImageSize, 1) },
                    handle.AddrOfPinnedObject(),
                    (uint)pixels.Length
                );
                Assert.AreEqual(ResultCode.Ok, result);
            }
            finally
            {
                handle.Free();
            }
            var center = (ImageSize / 2 * ImageSize + ImageSize / 2) * 4;
            return (pixels[center], pixels[center + 1], pixels[center + 2]);
        }

        public void Dispose()
        {
            _context.WaitAll();
            _target.Dispose();
            _world.Dispose();
            _renderContext.Teardown();
            _engine.Dispose();
        }
    }
}
