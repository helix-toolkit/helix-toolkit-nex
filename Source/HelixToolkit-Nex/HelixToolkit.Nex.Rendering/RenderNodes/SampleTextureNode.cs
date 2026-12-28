using HelixToolkit.Nex.Shaders.Frag;

namespace HelixToolkit.Nex.Rendering.RenderNodes;

public sealed class RenderToFinalNode(Format outputFormat)
    : SampleTextureNode(SampleTextureMode.SAMPLE_ONLY, outputFormat)
{
    public override string Name => nameof(RenderToFinalNode);
    public override Color4 DebugColor => Color.Yellow;

    protected override bool CanRender(in RenderResources res)
    {
        return res.RenderContext.FinalOutputTexture.Valid;
    }

    protected override void OnSetupRender(in RenderResources res)
    {
        res.Framebuf.Colors[0].Texture = res.RenderContext.FinalOutputTexture;
        res.Pass.Colors[0].ClearColor = Color.Transparent;
        res.Pass.Colors[0].LoadOp = LoadOp.Load;
        res.Pass.Colors[0].StoreOp = StoreOp.Store;
        res.Deps.PushTexture(res.Textures[SystemBufferNames.TextureColorF16Target]);
        MinValue = res.RenderContext.CameraParams.NearPlane;
        MaxValue = res.RenderContext.CameraParams.FarPlane;
    }

    public override void AddToGraph(RenderGraph graph)
    {
        graph.AddPass(
            RenderStage.Output,
            nameof(RenderToFinalNode),
            // TextureColorF16Target is the stable alias written by PostEffectsNode at the end
            // of its render loop. It always points to whichever ping-pong buffer holds the
            // final color result, regardless of how many effects ran.
            inputs: [new(SystemBufferNames.TextureColorF16Target, ResourceType.Texture)],
            outputs: [new(SystemBufferNames.FinalOutputTexture, ResourceType.Texture)]
        );
    }
}

public sealed class DebugDepthBufferNode()
    : SampleTextureNode(SampleTextureMode.DebugDepth, GraphicsSettings.IntermediateTargetFormat)
{
    public override string Name => nameof(DebugDepthBufferNode);
    public override Color4 DebugColor => Color.Red;

    protected override bool CanRender(in RenderResources res)
    {
        return true;
    }

    protected override void OnSetupRender(in RenderResources res)
    {
        res.Framebuf.Colors[0].Texture = res.Textures[SystemBufferNames.TextureColorF16Target];
        res.Pass.Colors[0].ClearColor = Color.Transparent;
        res.Pass.Colors[0].LoadOp = LoadOp.Load;
        res.Pass.Colors[0].StoreOp = StoreOp.Store;
        res.Deps.PushTexture(res.Textures[SystemBufferNames.TextureDepthF32]);
        MinValue = res.RenderContext.CameraParams.NearPlane;
        MaxValue = res.RenderContext.CameraParams.FarPlane;
    }

    public override void AddToGraph(RenderGraph graph)
    {
        graph.AddPass(
            RenderStage.Output,
            nameof(DebugDepthBufferNode),
            inputs: [new(SystemBufferNames.TextureDepthF32, ResourceType.Texture)],
            outputs: [new(SystemBufferNames.TextureColorF16Target, ResourceType.Texture)]
        );
    }
}

public sealed class DebugMeshIdNode()
    : SampleTextureNode(SampleTextureMode.DebugMeshId, GraphicsSettings.IntermediateTargetFormat)
{
    public override string Name => nameof(DebugDepthBufferNode);
    public override Color4 DebugColor => Color.Red;

    protected override bool CanRender(in RenderResources res)
    {
        return true;
    }

    protected override void OnSetupRender(in RenderResources res)
    {
        res.Framebuf.Colors[0].Texture = res.Textures[SystemBufferNames.TextureColorF16Target];
        res.Pass.Colors[0].ClearColor = Color.Black;
        res.Pass.Colors[0].LoadOp = LoadOp.Load;
        res.Pass.Colors[0].StoreOp = StoreOp.Store;
        res.Deps.PushTexture(res.Textures[SystemBufferNames.TextureEntityId]);
    }

    public override void AddToGraph(RenderGraph graph)
    {
        graph.AddPass(
            RenderStage.Output,
            nameof(DebugMeshIdNode),
            inputs: [new(SystemBufferNames.TextureEntityId, ResourceType.Texture)],
            outputs: [new(SystemBufferNames.TextureColorF16Target, ResourceType.Texture)]
        );
    }
}

public abstract class SampleTextureNode(SampleTextureMode mode, Format targetFormat) : RenderNode
{
    private static readonly ILogger _logger = LogManager.Create<SampleTextureNode>();
    private readonly SampleTextureMode _mode = mode;
    private readonly Format _targetFormat = targetFormat;
    private RenderPipelineResource _pipeline = RenderPipelineResource.Null;
    private SamplerRef _sampler = SamplerRef.Null;

    public float MinValue { set; get; } = 0.0f;
    public float MaxValue { set; get; } = 1.0f;

    protected override void OnRender(in RenderResources res)
    {
        Debug.Assert(_pipeline.Valid, "Pipeline is not valid.");
        var cmdBuffer = res.CmdBuffer;
        var deps = res.Deps;
        if (deps.TextureSpan[0].Index == 0)
        {
            _logger.LogWarning("Input texture for {NodeName} is not valid. Skipping render.", Name);
            return;
        }
        cmdBuffer.BindRenderPipeline(_pipeline);
        cmdBuffer.BindDepthState(DepthState.Disabled);
        cmdBuffer.PushConstants(
            new SampleTexturePushConstants()
            {
                SamplerId = _sampler,
                TextureId = deps.TextureSpan[0].Index,
                MinValue = MinValue,
                MaxValue = MaxValue,
            }
        );
        cmdBuffer.Draw(3); // Full-screen triangle
    }

    protected override bool OnSetup()
    {
        if (Context is null || ResourceManager is null)
        {
            _logger.LogError(
                "Context or ResourceManager is null, cannot set up SampleTextureNode."
            );
            return false;
        }
        _sampler = ResourceManager.SamplerRepository.GetOrCreate(
            SamplerStateDesc.PointClamp.DebugName,
            SamplerStateDesc.PointClamp
        );
        return CreatePipeline();
    }

    private bool CreatePipeline()
    {
        if (Context is null || Renderer is null)
        {
            return false;
        }
        _logger.LogInformation(
            "Creating pipeline for {Mode} with target format {Format}",
            _mode,
            _targetFormat
        );
        var shaderCompiler = new ShaderCompiler();
        var result = shaderCompiler.CompileVertexShader(
            GlslUtils.GetEmbeddedGlslShader("Vert.vsFullScreenQuad")
        );
        if (!result.Success)
        {
            throw new InvalidOperationException(
                $"Failed to compile vertex shader: {result.Errors}"
            );
        }
        using var vs = Renderer.ShaderRepository.GetOrCreateFromGlsl(
            ShaderStage.Vertex,
            result.Source!,
            [],
            "FullScreenQuad_VS"
        );
        result = shaderCompiler.CompileFragmentShader(
            GlslUtils.GetEmbeddedGlslShader("Frag.psSampleTexture")
        );
        if (!result.Success)
        {
            throw new InvalidOperationException(
                $"Failed to compile fragment shader: {result.Errors}"
            );
        }
        using var fs = Renderer.ShaderRepository.GetOrCreateFromGlsl(
            ShaderStage.Fragment,
            result.Source!,
            [],
            "SampleTexture_PS"
        );

        var pipelineDesc = new RenderPipelineDesc
        {
            VertexShader = vs,
            FragmentShader = fs,
            DebugName = "TextureCopy",
            FrontFaceWinding = WindingMode.CCW,
        };
        pipelineDesc.Colors[0].Format = _targetFormat;
        pipelineDesc.Colors[0].BlendEnabled = false;
        pipelineDesc.WriteSpecInfo(0, (uint)_mode);

        Disposer.Replace(ref _pipeline, Context.CreateRenderPipeline(pipelineDesc));
        return _pipeline.Valid;
    }

    /// <inheritdoc />
    protected override bool OnReloadShaders()
    {
        return CreatePipeline();
    }

    protected override void OnTeardown()
    {
        _pipeline.Dispose();
        base.OnTeardown();
    }
}
