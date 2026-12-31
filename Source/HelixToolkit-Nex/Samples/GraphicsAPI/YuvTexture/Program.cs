using System.Numerics;
using HelixToolkit.Nex;
using HelixToolkit.Nex.Graphics;
using HelixToolkit.Nex.Graphics.Vulkan;
using HelixToolkit.Nex.Maths;
using HelixToolkit.Nex.Sample.Application;

using var app = new App();
app.Run();

/// <summary>
/// Plays a generated video from an RGB, an NV12 and a planar 4:2:0 texture side by side.
/// </summary>
internal sealed class App() : Application(new ApplicationConfig { WindowWidth = 1280, WindowHeight = 300 })
{
    private const int VideoWidth = 640;
    private const int VideoHeight = 360;
    private const int NumPixels = VideoWidth * VideoHeight;

    private const string Vs = """
        #version 460
        layout (push_constant) uniform Constants {
            vec4 rect; // left, top, width, height; (0, 0) is the top left of the window
        } pc;
        layout (location = 0) out vec2 uv;
        void main() {
            uv = vec2(gl_VertexIndex & 1, gl_VertexIndex >> 1);
            vec2 pos = pc.rect.xy + uv * pc.rect.zw;
            // The viewport is flipped: Y points up
            gl_Position = vec4(pos.x * 2.0 - 1.0, 1.0 - pos.y * 2.0, 0.0, 1.0);
        }
        """;

    private const string RgbFs = """
        #version 460
        #extension GL_EXT_nonuniform_qualifier : require
        layout (constant_id = 0) const uint textureId = 0;
        layout (constant_id = 1) const uint samplerId = 0;
        layout (set = 0, binding = 0) uniform texture2D kTextures2D[];
        layout (set = 0, binding = 1) uniform sampler kSamplers[];
        layout (location = 0) in vec2 uv;
        layout (location = 0) out vec4 color;
        void main() {
            color = texture(sampler2D(kTextures2D[textureId], kSamplers[samplerId]), uv);
        }
        """;

    // The sampler converts to RGB. Vulkan requires a constant index for such samplers, so
    // every YUV texture needs its own pipeline.
    private const string YuvFs = """
        #version 460
        #extension GL_EXT_nonuniform_qualifier : require
        layout (constant_id = 0) const uint textureId = 0;
        layout (set = 0, binding = 3) uniform sampler2D kSamplerYUV[];
        layout (location = 0) in vec2 uv;
        layout (location = 0) out vec4 color;
        void main() {
            color = vec4(texture(kSamplerYUV[textureId], uv).rgb, 1.0);
        }
        """;

    private static readonly (byte R, byte G, byte B)[] Bars =
    [
        (255, 255, 255),
        (255, 255, 0),
        (0, 255, 255),
        (0, 255, 0),
        (255, 0, 255),
        (255, 0, 0),
        (0, 0, 255),
        (0, 0, 0),
    ];

    private readonly RenderPass _pass = new();
    private readonly Framebuffer _framebuffer = new();
    private readonly byte[] _rgba = new byte[NumPixels * 4];
    private readonly byte[] _nv12 = new byte[NumPixels * 3 / 2];
    private readonly byte[] _yuv420 = new byte[NumPixels * 3 / 2];
    private readonly TextureResource[] _textures = new TextureResource[3];
    private readonly RenderPipelineResource[] _pipelines = new RenderPipelineResource[3];
    private SamplerResource _sampler = SamplerResource.Null;
    private IContext? _ctx;
    private int _frame;

    public override string Name => "YUV textures: RGB source | NV12 | planar 4:2:0";

    protected override void Initialize()
    {
        base.Initialize();
        _ctx = VulkanBuilder.Create(
            new VulkanContextConfig
            {
                TerminateOnValidationError = true,
                OnCreateSurface = CreateSurface,
            },
            MainWindow.Instance,
            0
        );
        _ctx.RecreateSwapchain(MainWindow.Size.Width, MainWindow.Size.Height);
        _ctx.CreateSampler(SamplerStateDesc.LinearClamp, out _sampler).CheckResult();

        Format[] formats = [Format.RGBA_UN8, Format.YUV_NV12, Format.YUV_420p];
        for (var i = 0; i < formats.Length; ++i)
        {
            _ctx.CreateTexture(
                    new TextureDesc
                    {
                        Type = TextureType.Texture2D,
                        Format = formats[i],
                        Dimensions = new(VideoWidth, VideoHeight, 1),
                        Usage = TextureUsageBits.Sampled,
                    },
                    out _textures[i],
                    formats[i].ToString()
                )
                .CheckResult();
            _pipelines[i] = CreatePipeline(_ctx, i == 0 ? RgbFs : YuvFs, _textures[i].Handle.Index);
        }

        _pass.Colors[0] = new RenderPass.AttachmentDesc
        {
            ClearColor = new Color4(0.1f, 0.1f, 0.1f, 1),
            LoadOp = LoadOp.Clear,
            StoreOp = StoreOp.Store,
        };
    }

    private RenderPipelineResource CreatePipeline(
        IContext ctx,
        string fragmentShader,
        uint textureId
    )
    {
        ctx.CreateShaderModuleGlsl(Vs, ShaderStage.Vertex, out var vs).CheckResult();
        using var vertexShader = vs;
        ctx.CreateShaderModuleGlsl(fragmentShader, ShaderStage.Fragment, out var fs).CheckResult();
        using var pixelShader = fs;
        var desc = new RenderPipelineDesc
        {
            VertexShader = vs,
            FragmentShader = fs,
            Topology = Topology.TriangleStrip,
            CullMode = CullMode.None,
        };
        desc.Colors[0].Format = ctx.GetSwapchainFormat();
        desc.WriteSpecInfo(0, textureId);
        if (fragmentShader == RgbFs)
        {
            desc.WriteSpecInfo(1, _sampler.Handle.Index);
        }
        ctx.CreateRenderPipeline(desc, out var pipeline).CheckResult();
        return pipeline;
    }

    protected override void OnTick()
    {
        if (_ctx is not { } ctx)
        {
            return;
        }
        var target = ctx.GetCurrentSwapchainTexture();
        if (target.Empty)
        {
            return;
        }
        CreateFrame(_frame++);
        Upload(ctx, _textures[0], _rgba);
        Upload(ctx, _textures[1], _nv12);
        Upload(ctx, _textures[2], _yuv420);

        var commands = ctx.AcquireCommandBuffer();
        _framebuffer.Colors[0].Texture = target;
        commands.BeginRendering(_pass, _framebuffer, Dependencies.Empty);
        for (var i = 0; i < _pipelines.Length; ++i)
        {
            commands.BindRenderPipeline(_pipelines[i]);
            commands.PushConstants(new Vector4((i + 0.02f) / 3, 0.1f, 0.96f / 3, 0.8f));
            commands.Draw(4);
        }
        commands.EndRendering();
        ctx.Submit(commands, target);
    }

    private static unsafe void Upload(IContext ctx, TextureResource texture, byte[] data)
    {
        fixed (byte* p = data)
        {
            ctx.Upload(
                    texture.Handle,
                    new TextureRangeDesc { Dimensions = new(VideoWidth, VideoHeight, 1) },
                    (nint)p,
                    (uint)data.Length
                )
                .CheckResult();
        }
    }

    /// <summary>
    /// Colour bars above a grey ramp, with a white box moving over them.
    /// </summary>
    private static (byte R, byte G, byte B) GetPixel(int x, int y, int frame)
    {
        var boxX = frame * 2 % (VideoWidth - 64);
        if (x >= boxX && x < boxX + 64 && y is >= 200 and < 264)
        {
            return (255, 255, 255);
        }
        if (y < 270)
        {
            return Bars[x * Bars.Length / VideoWidth];
        }
        var grey = (byte)(x * 255 / (VideoWidth - 1));
        return (grey, grey, grey);
    }

    private void CreateFrame(int frame)
    {
        Parallel.For(
            0,
            VideoHeight,
            y =>
            {
                for (var x = 0; x < VideoWidth; ++x)
                {
                    var i = (y * VideoWidth) + x;
                    var (r, g, b) = GetPixel(x, y, frame);
                    _rgba[i * 4] = r;
                    _rgba[(i * 4) + 1] = g;
                    _rgba[(i * 4) + 2] = b;
                    _rgba[(i * 4) + 3] = 255;

                    // BT.709, narrow range
                    var luma = (0.2126f * r) + (0.7152f * g) + (0.0722f * b);
                    _nv12[i] = _yuv420[i] = (byte)MathF.Round(16 + (luma * 219 / 255));
                    if (x % 2 != 0 || y % 2 != 0)
                    {
                        continue;
                    }
                    // The top left pixel stands for its block of 2x2 pixels
                    var cb = (byte)MathF.Round(128 + ((b - luma) / 1.8556f * 224 / 255));
                    var cr = (byte)MathF.Round(128 + ((r - luma) / 1.5748f * 224 / 255));
                    var chroma = (y / 2 * (VideoWidth / 2)) + (x / 2);
                    _nv12[NumPixels + (chroma * 2)] = cb;
                    _nv12[NumPixels + (chroma * 2) + 1] = cr;
                    _yuv420[NumPixels + chroma] = cb;
                    _yuv420[NumPixels + (NumPixels / 4) + chroma] = cr;
                }
            }
        );
    }

    protected override void HandleResize(int width, int height)
    {
        _ctx!.RecreateSwapchain(width, height);
    }

    protected override void OnDisposing()
    {
        base.OnDisposing();
        foreach (var pipeline in _pipelines)
        {
            pipeline?.Dispose();
        }
        foreach (var texture in _textures)
        {
            texture?.Dispose();
        }
        _sampler.Dispose();
        _ctx?.Dispose();
    }
}
