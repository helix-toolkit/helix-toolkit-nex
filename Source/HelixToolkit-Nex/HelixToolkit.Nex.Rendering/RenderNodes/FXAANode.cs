namespace HelixToolkit.Nex.Rendering.RenderNodes;

/// <summary>
/// Named quality presets for the <see cref="FXAANode"/> anti-aliasing effect.
/// Each level tunes the three underlying FXAA parameters
/// (<c>contrastThreshold</c>, <c>relativeThreshold</c>, <c>subpixelBlending</c>)
/// according to the standard Timothy Lottes quality ladder.
/// </summary>
public enum FxaaQuality
{
    /// <summary>
    /// Fastest — most aggressive early-outs, minimal sub-pixel blending.
    /// Best for very low-end hardware or when fill-rate is the primary constraint.
    /// Parameters: contrastThreshold=0.0833, relativeThreshold=0.166, subpixelBlending=0.50
    /// </summary>
    Low = 0,

    /// <summary>
    /// Balanced quality / performance trade-off (Lottes "medium" preset).
    /// Suitable for the majority of real-time use cases.
    /// Parameters: contrastThreshold=0.0312, relativeThreshold=0.125, subpixelBlending=0.75
    /// </summary>
    Medium = 1,

    /// <summary>
    /// High quality — more sensitive edge detection and stronger sub-pixel smoothing.
    /// Parameters: contrastThreshold=0.0156, relativeThreshold=0.063, subpixelBlending=1.00
    /// </summary>
    High = 2,

    /// <summary>
    /// Maximum quality — detects the finest edges at the highest fill-rate cost.
    /// Equivalent to the Lottes "extreme" preset.
    /// Parameters: contrastThreshold=0.0078, relativeThreshold=0.031, subpixelBlending=1.00
    /// </summary>
    Ultra = 3,
}

/// <summary>
/// Shader-level debug visualisation modes for <see cref="FXAANode"/>.
/// Maps to specialization constant 0 (<c>FXAA_DEBUG_MODE</c>) in <c>psFxaa.glsl</c>.
/// </summary>
public enum FxaaDebugMode : uint
{
    /// <summary>Normal FXAA output.</summary>
    None = 0,

    /// <summary>
    /// Highlights every pixel that passed the contrast gate in red.
    /// Use this to confirm FXAA is firing and that edges are being detected.
    /// </summary>
    EdgeMask = 1,

    /// <summary>
    /// Renders the per-pixel blend amount as a blue (no blend) → red (max blend) heat map.
    /// </summary>
    BlendHeatMap = 2,
}

public sealed class FXAANode : RenderNode
{
    private static readonly ILogger _logger = LogManager.Create<FXAANode>();

    // Preset parameter table  [contrastThreshold, relativeThreshold, subpixelBlending]
    private static readonly (float Contrast, float Relative, float Subpixel)[] _presets =
    [
        (0.0833f, 0.166f, 0.50f), // Low
        (0.0312f, 0.125f, 0.75f), // Medium
        (0.0156f, 0.063f, 1.00f), // High
        (0.0078f, 0.031f, 1.00f), // Ultra
    ];

    private RenderPipelineResource _pipeline = RenderPipelineResource.Null;
    private RenderPipelineResource _debugEdgePipeline = RenderPipelineResource.Null;
    private RenderPipelineResource _debugBlendPipeline = RenderPipelineResource.Null;
    private SamplerRef _linearSampler = SamplerRef.Null;
    private readonly RenderPass _pass = new();
    private readonly Framebuffer _framebuffer = new();
    private readonly Dependencies _deps = new();

    // Backing fields for the custom-override properties.
    private float _contrastThreshold = _presets[(int)FxaaQuality.Medium].Contrast;
    private float _relativeThreshold = _presets[(int)FxaaQuality.Medium].Relative;
    private float _subpixelBlending = _presets[(int)FxaaQuality.Medium].Subpixel;

    // -----------------------------------------------------------------------
    // Public settings
    // -----------------------------------------------------------------------

    /// <summary>
    /// Selects a named quality preset that simultaneously sets
    /// <see cref="ContrastThreshold"/>, <see cref="RelativeThreshold"/>, and
    /// <see cref="SubpixelBlending"/> to their recommended values for that level.
    /// Assigning a new preset overwrites any previous manual overrides.
    /// Defaults to <see cref="FxaaQuality.Medium"/>.
    /// </summary>
    public FxaaQuality Quality
    {
        get => _quality;
        set
        {
            _quality = value;
            var (contrast, relative, subpixel) = _presets[(int)value];
            _contrastThreshold = contrast;
            _relativeThreshold = relative;
            _subpixelBlending = subpixel;
        }
    }
    private FxaaQuality _quality = FxaaQuality.Medium;

    /// <summary>
    /// Minimum local luma contrast required to trigger anti-aliasing on a pixel.
    /// Pixels whose neighbourhood contrast falls below this value are left untouched.
    /// Lower values detect more edges (higher quality, more fill-rate cost).
    /// Setting this property does not change <see cref="Quality"/>; it acts as a
    /// fine-grained override on top of the last applied preset.
    /// </summary>
    public float ContrastThreshold
    {
        get => _contrastThreshold;
        set => _contrastThreshold = value;
    }

    /// <summary>
    /// Contrast threshold expressed relative to the brightest neighbour.
    /// Prevents AA from firing in very dark regions where absolute contrast
    /// differences are negligible.
    /// Setting this property does not change <see cref="Quality"/>; it acts as a
    /// fine-grained override on top of the last applied preset.
    /// </summary>
    public float RelativeThreshold
    {
        get => _relativeThreshold;
        set => _relativeThreshold = value;
    }

    /// <summary>
    /// Controls the strength of sub-pixel anti-aliasing blending.
    /// <c>1.0</c> maximises blending (softest result); <c>0.0</c> disables it.
    /// Setting this property does not change <see cref="Quality"/>; it acts as a
    /// fine-grained override on top of the last applied preset.
    /// </summary>
    public float SubpixelBlending
    {
        get => _subpixelBlending;
        set => _subpixelBlending = value;
    }

    /// <summary>
    /// Selects a shader-level debug visualisation mode.
    /// Defaults to <see cref="FxaaDebugMode.None"/> (normal output).
    /// Changing this property does not require re-initialisation; the
    /// appropriate pre-compiled pipeline variant is selected each frame.
    /// </summary>
    public FxaaDebugMode DebugMode { get; set; } = FxaaDebugMode.None;

    public override string Name => nameof(FXAANode);
    public override Color4 DebugColor => Color.Cyan;

    protected override bool OnSetup()
    {
        if (ResourceManager is null)
        {
            _logger.LogError("ResourceManager is null during FXAA initialization.");
            return false;
        }

        _linearSampler = ResourceManager.SamplerRepository.GetOrCreate(
            SamplerStateDesc.LinearClamp.DebugName,
            SamplerStateDesc.LinearClamp
        );

        if (!_linearSampler.Valid)
        {
            return false;
        }

        return CreatePipeline().CheckResult() == ResultCode.Ok;
    }

    /// <inheritdoc />
    protected override bool OnReloadShaders()
    {
        return CreatePipeline() == ResultCode.Ok;
    }

    protected override void OnTeardown()
    {
        _pipeline.Dispose();
        _debugEdgePipeline.Dispose();
        _debugBlendPipeline.Dispose();
        base.OnTeardown();
    }

    // -----------------------------------------------------------------------
    // Helpers
    // -----------------------------------------------------------------------

    private ResultCode CreatePipeline()
    {
        if (Context is null)
        {
            _logger.LogError("Render context is null during FXAA pipeline creation.");
            return ResultCode.InvalidState;
        }

        var shaderCompiler = new ShaderCompiler();

        var fsResult = shaderCompiler.CompileFragmentShader(
            GlslUtils.GetEmbeddedGlslShader("Frag/psFxaa.glsl")
        );
        if (!fsResult.Success || fsResult.Source is null)
        {
            _logger.LogError(
                "Failed to compile FXAA fragment shader: {ERRORS}",
                string.Join("\n", fsResult.Errors)
            );
            return ResultCode.CompileError;
        }

        var vsResult = shaderCompiler.CompileVertexShader(
            GlslUtils.GetEmbeddedGlslShader("Vert/vsFullScreenQuad.glsl")
        );
        if (!vsResult.Success || vsResult.Source is null)
        {
            _logger.LogError(
                "Failed to compile full-screen quad vertex shader: {ERRORS}",
                string.Join("\n", vsResult.Errors)
            );
            return ResultCode.CompileError;
        }

        using var vs = Renderer!.ShaderRepository.GetOrCreateFromGlsl(
            ShaderStage.Vertex,
            vsResult.Source,
            [],
            "FullScreenQuad_Vertex"
        );
        using var fs = Renderer!.ShaderRepository.GetOrCreateFromGlsl(
            ShaderStage.Fragment,
            fsResult.Source,
            [],
            "Fxaa_Fragment"
        );

        Disposer.Replace(ref _pipeline, CreateVariantPipeline(vs, fs, FxaaDebugMode.None, "Fxaa"));
        Disposer.Replace(
            ref _debugEdgePipeline,
            CreateVariantPipeline(
                vs,
                fs,
                FxaaDebugMode.EdgeMask,
                "Fxaa_DebugEdge"
            )
        );
        Disposer.Replace(
            ref _debugBlendPipeline,
            CreateVariantPipeline(
                vs,
                fs,
                FxaaDebugMode.BlendHeatMap,
                "Fxaa_DebugBlend"
            )
        );

        if (!_pipeline.Valid || !_debugEdgePipeline.Valid || !_debugBlendPipeline.Valid)
        {
            _logger.LogError("One or more FXAA pipelines failed to create.");
            return ResultCode.RuntimeError;
        }

        return ResultCode.Ok;
    }

    private RenderPipelineResource CreateVariantPipeline(
        ShaderModuleResource vs,
        ShaderModuleResource fs,
        FxaaDebugMode mode,
        string debugName
    )
    {
        var desc = new RenderPipelineDesc
        {
            VertexShader = vs,
            FragmentShader = fs,
            DebugName = debugName,
            CullMode = CullMode.None,
            FrontFaceWinding = WindingMode.CCW,
        };
        desc.Colors[0] = ColorAttachment.CreateOpaque(GraphicsSettings.IntermediateTargetFormat);
        desc.WriteSpecInfo(0, (uint)mode);
        return Context!.CreateRenderPipeline(desc);
    }

    protected override bool CanRender(in RenderResources res)
    {
        return true;
    }

    protected override void OnSetupRender(in RenderResources res)
    {
        res.Pass.Colors[0].LoadOp = LoadOp.Load;
        res.Pass.Colors[0].StoreOp = StoreOp.Store;
        res.Pass.Colors[0].ClearColor = new Color4(0f, 0f, 0f, 1f);
        res.Deps.PushTexture(res.RenderContext.TextureColorF16Current);
        res.RenderContext.SwapIntermediateBuffers();
        res.Framebuf.Colors[0].Texture = res.RenderContext.TextureColorF16Current;
    }

    protected override void OnRender(in RenderResources res)
    {
        Debug.Assert(_pipeline.Valid, "FXAA pipeline is not valid.");

        var cmdBuffer = res.CmdBuffer;

        var dims = res.RenderContext.WindowSize;
        float tw = dims.Width > 0 ? 1.0f / dims.Width : 0f;
        float th = dims.Height > 0 ? 1.0f / dims.Height : 0f;

        var activePipeline = DebugMode switch
        {
            FxaaDebugMode.EdgeMask => _debugEdgePipeline,
            FxaaDebugMode.BlendHeatMap => _debugBlendPipeline,
            _ => _pipeline,
        };
        cmdBuffer.BindRenderPipeline(activePipeline);
        cmdBuffer.BindDepthState(DepthState.Disabled);
        cmdBuffer.PushConstants(
            new FxaaPushConstants
            {
                ColorTextureId = res.Deps.TextureSpan[0].Index,
                SamplerId = _linearSampler,
                TexelWidth = tw,
                TexelHeight = th,
                ContrastThreshold = _contrastThreshold,
                RelativeThreshold = _relativeThreshold,
                SubpixelBlending = _subpixelBlending,
            }
        );
        cmdBuffer.Draw(3);
    }

    public override void AddToGraph(RenderGraph graph)
    {
        graph.AddPingPongGroup(
            PingPongGroups.ColorF16,
            SystemBufferNames.TextureColorF16A,
            SystemBufferNames.TextureColorF16B
        );

        graph.AddPingPongPass(
            RenderStage.AntiAliasing,
            nameof(FXAANode),
            PingPongGroups.ColorF16,
            extraInputs: [],
            extraOutputs: [],
            after: [nameof(SMAANode)]
        );
    }
}
