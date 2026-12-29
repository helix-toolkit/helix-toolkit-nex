using System.Runtime.InteropServices;
using HelixToolkit.Nex.Engine.Cameras;
using HelixToolkit.Nex.Graphics.Vulkan;
using HelixToolkit.Nex.Maths;
using HelixToolkit.Nex.Rendering;
using HelixToolkit.Nex.Rendering.PostEffects;
using HelixToolkit.Nex.Rendering.RenderNodes;
using HelixToolkit.Nex.Repository;
using TextureHandle = HelixToolkit.Nex.Handle<HelixToolkit.Nex.Graphics.Texture>;

namespace HelixToolkit.Nex.Engine.Tests;

/// <summary>
/// Tests that the scene depth buffer only has a stencil aspect if a node or post effect needs it, and
/// that all built-in nodes work with both formats.
/// </summary>
[TestClass]
[TestCategory("GPURequired")]
[TestCategory("Integration")]
public sealed class StencilBufferTests
{
    private const int Size = 64;

    private static IContext? _context;

    [ClassInitialize]
    public static void ClassInit(TestContext context)
    {
        _context = VulkanBuilder.CreateHeadless(
            new VulkanContextConfig { TerminateOnValidationError = true }
        );
    }

    [ClassCleanup]
    public static void ClassCleanup() => _context?.Dispose();

    /// <summary>
    /// Marks the left half of the screen in the stencil buffer, then fills the marked pixels.
    /// </summary>
    private sealed class StencilNode : RenderNode
    {
        private RenderPipelineResource _mark = RenderPipelineResource.Null;
        private RenderPipelineResource _fill = RenderPipelineResource.Null;

        public override string Name => nameof(StencilNode);
        public override Color4 DebugColor => Color.Red;
        public override bool RequiresStencil => true;

        protected override bool OnSetup()
        {
            _mark = CreatePipeline(
                0.5f,
                new StencilState { DepthStencilPassOp = StencilOp.Replace, Reference = 1 },
                ColorWriteMask.None
            );
            _fill = CreatePipeline(
                1f,
                new StencilState { StencilCompareOp = CompareOp.Equal, Reference = 1 },
                ColorWriteMask.All
            );
            return _mark.Valid && _fill.Valid;
        }

        private RenderPipelineResource CreatePipeline(
            float width,
            StencilState stencil,
            ColorWriteMask writeMask
        )
        {
            using var vs = Context!.CreateShaderModuleGlsl(
                $$"""
                #version 460
                void main() {
                    vec2 uv = vec2(gl_VertexIndex & 1, gl_VertexIndex >> 1);
                    gl_Position = vec4(uv.x * float({{width}}) * 2.0 - 1.0, uv.y * 2.0 - 1.0, 1.0, 1.0);
                }
                """,
                ShaderStage.Vertex,
                "Stencil_VS"
            );
            using var fs = Context!.CreateShaderModuleGlsl(
                """
                #version 460
                layout (location = 0) out vec4 color;
                void main() { color = vec4(4.0); }
                """,
                ShaderStage.Fragment,
                "Stencil_FS"
            );
            var formats = Renderer!.RenderTargetFormats;
            var desc = new RenderPipelineDesc
            {
                VertexShader = vs,
                FragmentShader = fs,
                Topology = Topology.TriangleStrip,
                CullMode = CullMode.None,
                DepthFormat = formats.DepthFormat,
                StencilFormat = formats.StencilFormat,
                FrontFaceStencil = stencil,
                BackFaceStencil = stencil,
            };
            desc.Colors[0].Format = GraphicsSettings.IntermediateTargetFormat;
            desc.Colors[0].WriteMask = writeMask;
            return Context!.CreateRenderPipeline(desc);
        }

        protected override void OnTeardown()
        {
            _mark.Dispose();
            _fill.Dispose();
            base.OnTeardown();
        }

        protected override bool CanRender(in RenderResources res) => true;

        protected override void OnSetupRender(in RenderResources res)
        {
            res.Framebuf.Colors[0].Texture = res.Textures[SystemBufferNames.TextureColorF16Target];
            res.Pass.Colors[0].LoadOp = LoadOp.Load;
            res.Pass.Colors[0].StoreOp = StoreOp.Store;
            res.Framebuf.DepthStencil.Texture = res.Textures[SystemBufferNames.TextureDepthF32];
            res.Pass.Depth.LoadOp = LoadOp.Load;
            res.Pass.Depth.StoreOp = StoreOp.Store;
            // Not cleared here: the frame starts with a stencil of 0
            res.Pass.Stencil.LoadOp = LoadOp.Load;
            res.Pass.Stencil.StoreOp = StoreOp.Store;
            res.Pass.DepthState = DepthState.Disabled;
        }

        protected override void OnRender(in RenderResources res)
        {
            res.CmdBuffer.BindRenderPipeline(_mark);
            res.CmdBuffer.Draw(4);
            res.CmdBuffer.BindRenderPipeline(_fill);
            res.CmdBuffer.Draw(4);
        }

        public override void AddToGraph(RenderGraph graph) =>
            graph.AddPass(
                RenderStage.Opaque,
                Name,
                inputs: [new(SystemBufferNames.TextureDepthF32, ResourceType.Texture)],
                outputs: [new(SystemBufferNames.TextureColorF16Target, ResourceType.Texture)],
                after: [nameof(ForwardPlusOpaqueNode)]
            );
    }

    private sealed class StencilEffect : PostEffect
    {
        public override string Name => nameof(StencilEffect);
        public override Color4 DebugColor => Color.Red;
        public override uint Priority => 0;
        public override bool RequiresStencil => true;

        public override bool Apply(in RenderResources res, ref string readSlot, ref string writeSlot) =>
            false;

        protected override ResultCode OnTearingDown() => ResultCode.Ok;
    }

    private static EngineBuilder CreateBuilder() =>
        EngineBuilder
            .Create(_context!)
            .WithDefaultNodes(false)
            .WithShadowMap()
            .WithEnvironment()
            .WithSkyAtmosphere()
            .WithSSAO()
            .WithPostEffects(static effects =>
            {
                effects.AddEffect(new WireframePostEffect());
                effects.AddEffect(new BoundingBoxPostEffect());
            })
            .RenderToCustomTarget(Format.RGBA_UN8);

    private static byte[] Render(Engine engine)
    {
        var context = _context!;
        var renderContext = engine.CreateRenderContext();
        renderContext.Initialize();
        using var world = engine.CreateWorldDataProvider();
        world.Initialize();
        using var target = context.CreateRenderTarget2D(Format.RGBA_UN8, Size, Size, debugName: "Target");
        var camera = new PerspectiveCamera { Position = new Vector3(0, 0, 5), Target = Vector3.Zero };
        var pixels = new byte[Size * Size * 4];
        var handle = GCHandle.Alloc(pixels, GCHandleType.Pinned);
        try
        {
            for (var i = 0; i < 3; ++i)
            {
                renderContext.Update(new Size(Size, Size), camera);
                engine.BeginFrame();
                var commands = engine.RenderOffscreen(renderContext, world, target);
                engine.Submit(commands, TextureHandle.Null);
            }
            context.WaitAll();
            context
                .Download(
                    target,
                    new TextureRangeDesc { Dimensions = new Dimensions(Size, Size, 1) },
                    handle.AddrOfPinnedObject(),
                    (uint)pixels.Length
                )
                .CheckResult();
        }
        finally
        {
            handle.Free();
            renderContext.Teardown();
        }
        return pixels;
    }

    [TestMethod]
    public void WithoutStencilUser_DepthBufferHasNoStencil()
    {
        using var engine = CreateBuilder().Build();

        Assert.AreEqual(GraphicsSettings.DepthBufferFormat, engine.Renderer.RenderTargetFormats.DepthFormat);
        Assert.IsFalse(engine.Renderer.RenderTargetFormats.HasStencil);
        Render(engine);
    }

    [TestMethod]
    public void StencilNode_GetsStencilBuffer()
    {
        using var engine = CreateBuilder().AddNode(new StencilNode()).Build();

        Assert.AreEqual(Format.Z_F32_S_UI8, engine.Renderer.RenderTargetFormats.DepthFormat);
        var pixels = Render(engine);
        for (var i = 0; i < Size * Size; ++i)
        {
            var expected = i % Size < Size / 2;
            Assert.AreEqual(expected, pixels[i * 4] > 128, $"Pixel ({i % Size}, {i / Size})");
        }
    }

    [TestMethod]
    public void StencilPostEffect_GetsStencilBuffer()
    {
        using var engine = CreateBuilder()
            .WithPostEffects(static effects => effects.AddEffect(new StencilEffect()))
            .Build();

        Assert.IsTrue(engine.Renderer.RenderTargetFormats.HasStencil);
    }

    [TestMethod]
    public void EnginesOnOneContext_HaveTheirOwnFormat()
    {
        using var plain = CreateBuilder().Build();
        using var stencil = CreateBuilder().WithStencilBuffer().Build();

        Assert.IsFalse(plain.Renderer.RenderTargetFormats.HasStencil);
        Assert.IsTrue(stencil.Renderer.RenderTargetFormats.HasStencil);
        Render(stencil);
        Render(plain);
    }

    [TestMethod]
    public void StencilUserAddedLater_NeedsStencilBuffer()
    {
        using var plain = CreateBuilder().Build();
        using var node = new StencilNode();
        Assert.ThrowsExactly<InvalidOperationException>(() => plain.AddNode(node));
        Assert.IsFalse(plain.TryGetRenderNode(nameof(StencilNode), out _));

        using var stencil = CreateBuilder().WithStencilBuffer().Build();
        Assert.IsTrue(stencil.AddNode(new StencilNode()));
    }
}
