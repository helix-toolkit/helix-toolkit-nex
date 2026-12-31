using RenderPipelineHandle = HelixToolkit.Nex.Handle<HelixToolkit.Nex.Graphics.RenderPipeline>;
using TextureHandle = HelixToolkit.Nex.Handle<HelixToolkit.Nex.Graphics.Texture>;

namespace HelixToolkit.Nex.Tests.Vulkan;

/// <summary>
/// Draws with the stencil aspect of a depth-stencil texture and checks which pixels are filled.
/// </summary>
[TestClass]
[TestCategory("GPURequired")]
public sealed class StencilRenderTests
{
    private const int Size = 32;

    // Covers the columns x < width at a constant depth
    private const string Vs = """
        #version 460
        layout (constant_id = 0) const float width = 1.0;
        layout (constant_id = 1) const float depth = 0.5;
        void main() {
            vec2 uv = vec2(gl_VertexIndex & 1, gl_VertexIndex >> 1);
            gl_Position = vec4(uv.x * width * 2.0 - 1.0, uv.y * 2.0 - 1.0, depth, 1.0);
        }
        """;

    private const string Fs = """
        #version 460
        layout (location = 0) out vec4 color;
        void main() { color = vec4(1.0); }
        """;

    private readonly VulkanContext _context = (VulkanContext)
        VulkanBuilder.CreateHeadless(new VulkanContextConfig { TerminateOnValidationError = true });

    private readonly List<IDisposable> _resources = [];
    private readonly Framebuffer _framebuffer = new();

    [TestInitialize]
    public void Initialize()
    {
        _framebuffer.Colors[0].Texture = CreateTarget(Format.RGBA_UN8);
        _framebuffer.DepthStencil.Texture = CreateTarget(Format.Z_F32_S_UI8);
    }

    [TestCleanup]
    public void Cleanup()
    {
        _context.WaitAll();
        _resources.ForEach(static r => r.Dispose());
        _context.Dispose();
    }

    private TextureHandle CreateTarget(Format format)
    {
        _context
            .CreateTexture(
                new TextureDesc
                {
                    Type = TextureType.Texture2D,
                    Format = format,
                    Dimensions = new(Size, Size, 1),
                    Usage = TextureUsageBits.Attachment | TextureUsageBits.Sampled,
                },
                out var texture,
                format.ToString()
            )
            .CheckResult();
        _resources.Add(texture);
        return texture.Handle;
    }

    private RenderPipelineHandle CreatePipeline(
        StencilState stencil,
        bool writeColor,
        float width = 1f,
        float depth = 0.5f
    )
    {
        _context.CreateShaderModuleGlsl(Vs, ShaderStage.Vertex, out var vs).CheckResult();
        _context.CreateShaderModuleGlsl(Fs, ShaderStage.Fragment, out var fs).CheckResult();
        using (vs)
        using (fs)
        {
            var desc = new RenderPipelineDesc
            {
                VertexShader = vs,
                FragmentShader = fs,
                Topology = Topology.TriangleStrip,
                CullMode = CullMode.None,
                DepthFormat = Format.Z_F32_S_UI8,
                StencilFormat = Format.Z_F32_S_UI8,
                FrontFaceStencil = stencil,
                BackFaceStencil = stencil,
            };
            desc.Colors[0].Format = Format.RGBA_UN8;
            desc.Colors[0].WriteMask = writeColor ? ColorWriteMask.All : ColorWriteMask.None;
            desc.WriteSpecInfo(0, width);
            desc.WriteSpecInfo(1, depth);
            _context.CreateRenderPipeline(desc, out var pipeline).CheckResult();
            _resources.Add(pipeline);
            return pipeline.Handle;
        }
    }

    private static RenderPass CreatePass(bool clear) =>
        new()
        {
            Colors =
            {
                [0] = new RenderPass.AttachmentDesc
                {
                    LoadOp = clear ? LoadOp.Clear : LoadOp.Load,
                    StoreOp = StoreOp.Store,
                },
            },
            Depth = new RenderPass.AttachmentDesc
            {
                LoadOp = clear ? LoadOp.Clear : LoadOp.Load,
                StoreOp = StoreOp.Store,
            },
            Stencil = new RenderPass.AttachmentDesc
            {
                LoadOp = clear ? LoadOp.Clear : LoadOp.Load,
                StoreOp = StoreOp.Store,
            },
        };

    private void Draw(RenderPass pass, params RenderPipelineHandle[] pipelines)
    {
        var commands = _context.AcquireCommandBuffer();
        commands.BeginRendering(pass, _framebuffer, Dependencies.Empty);
        foreach (var pipeline in pipelines)
        {
            commands.BindRenderPipeline(pipeline);
            commands.Draw(4);
        }
        commands.EndRendering();
        _context.Submit(commands, default, default);
    }

    private unsafe void AssertFilledColumns(int expected)
    {
        var pixels = new byte[Size * Size * 4];
        fixed (byte* p = pixels)
        {
            _context
                .Download(
                    _framebuffer.Colors[0].Texture,
                    new TextureRangeDesc { Dimensions = new(Size, Size, 1) },
                    (nint)p,
                    (uint)pixels.Length
                )
                .CheckResult();
        }
        for (var i = 0; i < Size * Size; ++i)
        {
            var filled = pixels[i * 4] == 255;
            Assert.AreEqual(i % Size < expected, filled, $"Pixel ({i % Size}, {i / Size})");
        }
    }

    [TestMethod]
    public void NotEqualZero_FillsOnlyCountedPixels()
    {
        var count = CreatePipeline(
            new StencilState { DepthStencilPassOp = StencilOp.IncrementWrap },
            writeColor: false,
            width: 0.5f
        );
        var fill = CreatePipeline(
            new StencilState { StencilCompareOp = CompareOp.NotEqual },
            writeColor: true,
            depth: 0.6f
        );

        Draw(CreatePass(clear: true), count);
        Draw(CreatePass(clear: false), fill); // The stencil is kept between passes

        AssertFilledColumns(Size / 2);
    }

    [TestMethod]
    public void StencilClear_KeepsLoadedDepth()
    {
        var clearDepth = CreatePass(clear: true);
        clearDepth.Depth.ClearDepth = 0.8f;
        Draw(clearDepth);

        var pass = CreatePass(clear: false);
        pass.Stencil.LoadOp = LoadOp.Clear;
        pass.Stencil.ClearStencil = 5;
        var isFive = new StencilState { StencilCompareOp = CompareOp.Equal, Reference = 5 };
        Draw(
            pass,
            CreatePipeline(isFive, writeColor: true, depth: 0.5f), // Behind the loaded depth
            CreatePipeline(isFive, writeColor: true, width: 0.25f, depth: 0.9f)
        );

        AssertFilledColumns(Size / 4);
    }

    [TestMethod]
    [DataRow(0x0Fu, 0xFFu, 0x0Fu, true)]
    [DataRow(0x0Fu, 0xFFu, 0xFFu, false)]
    [DataRow(0xFFu, 0xF0u, 0xF3u, true)]
    public void ReferenceAndMasks_AreSeparate(uint writeMask, uint readMask, uint compared, bool fills)
    {
        var write = CreatePipeline(
            new StencilState
            {
                DepthStencilPassOp = StencilOp.Replace,
                Reference = 0xFF,
                WriteMask = writeMask,
            },
            writeColor: false
        );
        var fill = CreatePipeline(
            new StencilState
            {
                StencilCompareOp = CompareOp.Equal,
                Reference = compared,
                ReadMask = readMask,
            },
            writeColor: true,
            depth: 0.6f
        );

        Draw(CreatePass(clear: true), write, fill);

        AssertFilledColumns(fills ? Size : 0);
    }
}
