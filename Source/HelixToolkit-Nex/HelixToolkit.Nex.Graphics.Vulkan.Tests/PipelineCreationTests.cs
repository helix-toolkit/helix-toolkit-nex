namespace HelixToolkit.Nex.Tests.Vulkan;

[TestClass]
[TestCategory("GPURequired")]
public sealed class PipelineCreationTests
{
    private const string Vs = """
        #version 460
        void main() { gl_Position = vec4(0.0, 0.0, 0.0, 1.0); }
        """;

    private const string Fs = """
        #version 460
        layout (location = 0) out vec4 color;
        void main() { color = vec4(1.0); }
        """;

    private const string Cs = """
        #version 460
        layout (local_size_x = 1) in;
        void main() { }
        """;

    private static VulkanContext CreateContext() =>
        (VulkanContext)
            VulkanBuilder.CreateHeadless(
                new VulkanContextConfig { TerminateOnValidationError = true }
            );

    private static TextureResource CreateTexture(IContext context)
    {
        context
            .CreateTexture(
                new TextureDesc
                {
                    Type = TextureType.Texture2D,
                    Format = Format.RGBA_UN8,
                    Dimensions = new(4, 4, 1),
                    Usage = TextureUsageBits.Attachment | TextureUsageBits.Sampled,
                },
                out var texture,
                "Texture"
            )
            .CheckResult();
        return texture;
    }

    /// <summary>
    /// Textures created while a frame is recorded can change the descriptor set layout, so that the
    /// pipelines are created again. The frame still uses the old ones.
    /// </summary>
    [TestMethod]
    public void LayoutChangeWhileRecording_KeepsTheBoundPipelines()
    {
        using var context = CreateContext();
        context.CreateShaderModuleGlsl(Vs, ShaderStage.Vertex, out var vs).CheckResult();
        context.CreateShaderModuleGlsl(Fs, ShaderStage.Fragment, out var fs).CheckResult();
        using var vertexShader = vs;
        using var fragmentShader = fs;
        var desc = new RenderPipelineDesc { VertexShader = vs, FragmentShader = fs };
        desc.Colors[0].Format = Format.RGBA_UN8;
        context.CreateRenderPipeline(desc, out var pipeline).CheckResult();
        using var renderPipeline = pipeline;
        using var target = CreateTexture(context);
        var pass = new RenderPass();
        pass.Colors[0] = new RenderPass.AttachmentDesc
        {
            LoadOp = LoadOp.Clear,
            StoreOp = StoreOp.Store,
        };
        var framebuffer = new Framebuffer();
        framebuffer.Colors[0].Texture = target.Handle;
        var textures = new List<TextureResource>();

        var commands = context.AcquireCommandBuffer();
        for (var i = 0; i < 2; ++i)
        {
            commands.BeginRendering(pass, framebuffer, Dependencies.Empty);
            commands.BindRenderPipeline(pipeline);
            commands.Draw(3);
            commands.EndRendering();
            var layout = context.CurrentMaxTextures;
            while (textures.Count <= layout)
            {
                textures.Add(CreateTexture(context));
            }
        }
        context.Submit(commands, default, default);
        context.WaitDeviceIdle();

        foreach (var texture in textures)
        {
            texture.Dispose();
        }
    }

    /// <summary>
    /// The names of the entry points must stay valid until the pipeline is created.
    /// </summary>
    [TestMethod]
    [Timeout(60000)]
    public void GarbageCollections_DoNotAffectPipelines()
    {
        using var context = CreateContext();
        context.CreateShaderModuleGlsl(Vs, ShaderStage.Vertex, out var vs).CheckResult();
        context.CreateShaderModuleGlsl(Fs, ShaderStage.Fragment, out var fs).CheckResult();
        context.CreateShaderModuleGlsl(Cs, ShaderStage.Compute, out var cs).CheckResult();
        using var vertexShader = vs;
        using var fragmentShader = fs;
        using var computeShader = cs;
        using var stop = new CancellationTokenSource();
        var collector = Task.Factory.StartNew(
            () =>
            {
                while (!stop.IsCancellationRequested)
                {
                    // Triggers collections and overwrites the freed memory
                    for (var i = 0; i < 2000; ++i)
                    {
                        new byte[32].AsSpan().Fill(0x7f);
                    }
                }
            },
            TaskCreationOptions.LongRunning
        );
        try
        {
            for (var i = 0; i < 200; ++i)
            {
                var desc = new RenderPipelineDesc { VertexShader = vs, FragmentShader = fs };
                desc.Colors[0].Format = Format.RGBA_UN8;
                context.CreateRenderPipeline(desc, out var render).CheckResult();
                using (render)
                {
                    Assert.IsTrue(context.GetVkPipeline(render.Handle, 0).IsNotNull);
                }
                context
                    .CreateComputePipeline(
                        new ComputePipelineDesc { ComputeShader = cs },
                        out var compute
                    )
                    .CheckResult();
                using (compute)
                {
                    Assert.IsTrue(context.GetVkPipeline(compute.Handle).IsNotNull);
                }
            }
        }
        finally
        {
            stop.Cancel();
            collector.Wait();
        }
    }
}
