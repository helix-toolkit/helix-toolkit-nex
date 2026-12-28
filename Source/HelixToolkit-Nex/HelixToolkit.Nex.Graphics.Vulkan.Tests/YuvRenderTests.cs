namespace HelixToolkit.Nex.Tests.Vulkan;

/// <summary>
/// Draws multi-planar textures and compares the pixels with the colours they were encoded from.
/// </summary>
[TestClass]
[TestCategory("GPURequired")]
public sealed class YuvRenderTests
{
    private const int Size = 32;

    private const string Vs = """
        #version 460
        layout (location = 0) out vec2 uv;
        void main() {
            uv = vec2(gl_VertexIndex & 2, (gl_VertexIndex << 1) & 2);
            // The viewport is flipped: Y points up
            gl_Position = vec4(uv.x * 2.0 - 1.0, 1.0 - uv.y * 2.0, 0.0, 1.0);
        }
        """;

    // Samplers with a YCbCr conversion must be indexed by a constant
    private const string Fs = """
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

    // Top left, top right, bottom left, bottom right. BT.709, narrow range.
    private static readonly (byte Y, byte Cb, byte Cr, byte R, byte G, byte B)[] Quadrants =
    [
        (63, 102, 240, 255, 0, 0),
        (173, 42, 26, 0, 255, 0),
        (32, 240, 118, 0, 0, 255),
        (235, 128, 128, 255, 255, 255),
    ];

    private static int Quadrant(int x, int y, int size) =>
        (x < size / 2 ? 0 : 1) + (y < size / 2 ? 0 : 2);

    private static byte[] CreateData(Format format)
    {
        const int Half = Size / 2;
        var data = new byte[Size * Size * 3 / 2];
        for (var i = 0; i < Size * Size; ++i)
        {
            data[i] = Quadrants[Quadrant(i % Size, i / Size, Size)].Y;
        }
        for (var i = 0; i < Half * Half; ++i)
        {
            var color = Quadrants[Quadrant(i % Half, i / Half, Half)];
            var (cb, cr) =
                format == Format.YUV_NV12 ? (i * 2, (i * 2) + 1) : (i, (Half * Half) + i);
            data[(Size * Size) + cb] = color.Cb;
            data[(Size * Size) + cr] = color.Cr;
        }
        return data;
    }

    private static unsafe TextureResource CreateYuvTexture(VulkanContext context, Format format)
    {
        fixed (byte* p = CreateData(format))
        {
            var result = context.CreateTexture(
                new TextureDesc
                {
                    Type = TextureType.Texture2D,
                    Format = format,
                    Dimensions = new(Size, Size, 1),
                    Usage = TextureUsageBits.Sampled,
                    Data = (nint)p,
                    DataSize = Size * Size * 3 / 2,
                },
                out var texture,
                "Yuv"
            );
            if (result == ResultCode.NotSupported)
            {
                Assert.Inconclusive($"The device does not support {format}.");
            }
            result.CheckResult();
            return texture;
        }
    }

    private static RenderPipelineResource CreatePipeline(VulkanContext context, uint textureId)
    {
        context.CreateShaderModuleGlsl(Vs, ShaderStage.Vertex, out var vs).CheckResult();
        context.CreateShaderModuleGlsl(Fs, ShaderStage.Fragment, out var fs).CheckResult();
        using (vs)
        using (fs)
        {
            var desc = new RenderPipelineDesc
            {
                VertexShader = vs,
                FragmentShader = fs,
                Topology = Topology.Triangle,
            };
            desc.Colors[0].Format = Format.RGBA_UN8;
            desc.WriteSpecInfo(0, textureId);
            context.CreateRenderPipeline(desc, out var pipeline).CheckResult();
            return pipeline;
        }
    }

    private static unsafe byte[] Draw(VulkanContext context, RenderPipelineResource pipeline)
    {
        context
            .CreateTexture(
                new TextureDesc
                {
                    Type = TextureType.Texture2D,
                    Format = Format.RGBA_UN8,
                    Dimensions = new(Size, Size, 1),
                    Usage = TextureUsageBits.Attachment | TextureUsageBits.Sampled,
                },
                out var target,
                "Target"
            )
            .CheckResult();
        using var _ = target;
        var pass = new RenderPass();
        pass.Colors[0] = new RenderPass.AttachmentDesc
        {
            ClearColor = new Color4(1, 0, 1, 1),
            LoadOp = LoadOp.Clear,
            StoreOp = StoreOp.Store,
        };
        var framebuffer = new Framebuffer();
        framebuffer.Colors[0].Texture = target.Handle;

        var commands = context.AcquireCommandBuffer();
        commands.BeginRendering(pass, framebuffer, Dependencies.Empty);
        commands.BindRenderPipeline(pipeline);
        commands.Draw(3);
        commands.EndRendering();
        context.Submit(commands, default, default);

        var pixels = new byte[Size * Size * 4];
        fixed (byte* p = pixels)
        {
            context
                .Download(
                    target.Handle,
                    new TextureRangeDesc { Dimensions = new(Size, Size, 1) },
                    (nint)p,
                    (uint)pixels.Length
                )
                .CheckResult();
        }
        return pixels;
    }

    private static void AssertQuadrants(byte[] pixels)
    {
        for (var i = 0; i < 4; ++i)
        {
            var x = (Size / 4) + (i % 2 * Size / 2);
            var y = (Size / 4) + (i / 2 * Size / 2);
            var pixel = pixels.AsSpan(((y * Size) + x) * 4, 3).ToArray();
            var expected = Quadrants[i];
            Assert.IsTrue(
                Math.Abs(pixel[0] - expected.R) <= 4
                    && Math.Abs(pixel[1] - expected.G) <= 4
                    && Math.Abs(pixel[2] - expected.B) <= 4,
                $"Quadrant {i} is ({string.Join(", ", pixel)}) instead of "
                    + $"({expected.R}, {expected.G}, {expected.B})."
            );
        }
    }

    private static VulkanContext CreateContext() =>
        (VulkanContext)
            VulkanBuilder.CreateHeadless(
                new VulkanContextConfig { TerminateOnValidationError = true }
            );

    [TestMethod]
    [DataRow(Format.YUV_NV12)]
    [DataRow(Format.YUV_420p)]
    public void YuvTexture_IsDrawnInItsColors(Format format)
    {
        using var context = CreateContext();
        using var texture = CreateYuvTexture(context, format);
        using var pipeline = CreatePipeline(context, texture.Handle.Index);

        AssertQuadrants(Draw(context, pipeline));
    }

    [TestMethod]
    public void BothYuvFormats_AreDrawnAfterEachOther()
    {
        using var context = CreateContext();
        using var nv12 = CreateYuvTexture(context, Format.YUV_NV12);
        using var nv12Pipeline = CreatePipeline(context, nv12.Handle.Index);
        AssertQuadrants(Draw(context, nv12Pipeline));

        using var yuv420 = CreateYuvTexture(context, Format.YUV_420p);
        using var yuv420Pipeline = CreatePipeline(context, yuv420.Handle.Index);

        AssertQuadrants(Draw(context, yuv420Pipeline));
        AssertQuadrants(Draw(context, nv12Pipeline));
    }
}
