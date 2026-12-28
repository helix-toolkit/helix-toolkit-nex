using System.Text;
using HelixToolkit.Nex.Shaders.Frag;

namespace HelixToolkit.Nex.Rendering.RenderNodes;

/// <summary>
/// Named quality presets for the <see cref="SMAANode"/> post-processing effect.
/// Each level maps to a recommended luminance-contrast <c>edgeThreshold</c> value
/// from the standard SMAA quality ladder.
/// </summary>
public enum SMAAQuality
{
    /// <summary>
    /// Fastest — only the most prominent edges are detected.
    /// Best for very low-end hardware or when fill-rate is the primary constraint.
    /// EdgeThreshold = 0.15
    /// </summary>
    Low = 0,

    /// <summary>
    /// Balanced quality / performance trade-off (SMAA "medium" preset).
    /// Suitable for the majority of real-time use cases.
    /// EdgeThreshold = 0.1
    /// </summary>
    Medium = 1,

    /// <summary>
    /// High quality — finer edges are detected at increased fill-rate cost.
    /// EdgeThreshold = 0.05
    /// </summary>
    High = 2,

    /// <summary>
    /// Maximum quality — detects the subtlest luminance edges.
    /// Equivalent to the SMAA "ultra" preset.
    /// EdgeThreshold = 0.02
    /// </summary>
    Ultra = 3,
}

/// <summary>
/// Selects the edge-detection metric used by the <see cref="SMAANode"/> edge-detection pass.
/// </summary>
public enum SMAAEdgeDetection
{
    /// <summary>
    /// Luminance-based edge detection (single channel per tap). Fastest, but
    /// misses edges between iso-luminant colours.
    /// </summary>
    Luma = 0,

    /// <summary>
    /// Colour-based edge detection (maximum per-channel delta). Detects edges
    /// between colours of equal luminance at a modest extra fill-rate cost.
    /// </summary>
    Color = 1,
}

/// <summary>
/// Shader-level debug visualisations for <see cref="SMAANode"/>. Applied in the
/// neighbourhood-blending pass and mapped to specialization constant 1
/// (<c>SMAA_DEBUG</c>) in <c>psSmaa.glsl</c>. Use these to confirm each stage is
/// producing data when tuning quality.
/// </summary>
public enum SMAADebugMode : uint
{
    /// <summary>Normal anti-aliased output.</summary>
    None = 0,

    /// <summary>
    /// Shows the edge mask (red = left edge, green = top edge). If this is mostly
    /// black, raise the quality preset / lower <see cref="SMAANode.EdgeThreshold"/>
    /// or switch to <see cref="SMAAEdgeDetection.Color"/>.
    /// </summary>
    Edges = 1,

    /// <summary>
    /// Shows the blending-weight magnitude (brighter = stronger). Black here while
    /// <see cref="Edges"/> shows edges points at the weight-computation stage.
    /// </summary>
    Weights = 2,

    /// <summary>
    /// Heat-map of the final per-pixel blend strength (blue = none, red = maximum).
    /// </summary>
    BlendStrength = 3,
}

public sealed class SMAANode : RenderNode
{
    private static readonly ILogger _logger = LogManager.Create<SMAANode>();

    // Preset edge-threshold table, indexed by SmaaQuality.
    private static readonly float[] _presets =
    [
        0.15f, // Low
        0.10f, // Medium
        0.05f, // High
        0.02f, // Ultra
    ];

    private static readonly byte[] _passNameEdgeDetection = Encoding.UTF8.GetBytes(
        "SMAA Edge Detection"
    );
    private static readonly byte[] _passNameBlendingWeights = Encoding.UTF8.GetBytes(
        "SMAA Blending Weights"
    );
    private static readonly byte[] _passNameNeighbourhoodBlending = Encoding.UTF8.GetBytes(
        "SMAA Neighbourhood Blending"
    );

    private static readonly string _areaTexDX11Name =
        "HelixToolkit.Nex.Rendering.Assets.SMAA.AreaTexDX10.dds";
    private static readonly string _searchTexName =
        "HelixToolkit.Nex.Rendering.Assets.SMAA.SearchTex.dds";

    // One pipeline per SmaaMode specialization constant.
    private RenderPipelineResource _edgePipeline = RenderPipelineResource.Null;
    private RenderPipelineResource _weightPipeline = RenderPipelineResource.Null;
    private RenderPipelineResource _blendPipeline = RenderPipelineResource.Null;

    // Debug blend-stage variants (SMAA_DEBUG specialization constant), selected by DebugMode.
    private RenderPipelineResource _blendDebugEdges = RenderPipelineResource.Null;
    private RenderPipelineResource _blendDebugWeights = RenderPipelineResource.Null;
    private RenderPipelineResource _blendDebugStrength = RenderPipelineResource.Null;

    private SamplerRef _linearSampler = SamplerRef.Null;
    private TextureRef _areaTex = TextureRef.Null;
    private TextureRef _searchTex = TextureRef.Null;

    // Backing field for EdgeThreshold.
    private float _edgeThreshold = _presets[(int)SMAAQuality.Medium];

    // -----------------------------------------------------------------------
    // Public settings
    // -----------------------------------------------------------------------

    /// <summary>
    /// Selects a named quality preset that sets <see cref="EdgeThreshold"/> to the
    /// recommended value for that level. Assigning a new preset overwrites any
    /// previous manual override of <see cref="EdgeThreshold"/>.
    /// Defaults to <see cref="SMAAQuality.Medium"/>.
    /// </summary>
    public SMAAQuality Quality
    {
        get => _quality;
        set
        {
            _quality = value;
            _edgeThreshold = _presets[(int)value];
        }
    }
    private SMAAQuality _quality = SMAAQuality.Medium;

    /// <summary>
    /// Luminance-contrast threshold above which a pixel is classified as an edge.
    /// Lower values detect more edges (sharper AA, more fill-rate cost).
    /// Setting this property does not change <see cref="Quality"/>; it acts as a
    /// fine-grained override on top of the last applied preset.
    /// Defaults to <c>0.1</c> (the <see cref="SMAAQuality.Medium"/> preset value).
    /// </summary>
    public float EdgeThreshold
    {
        get => _edgeThreshold;
        set => _edgeThreshold = value;
    }

    /// <summary>
    /// Selects the metric used by the edge-detection pass. <see cref="SMAAEdgeDetection.Color"/>
    /// detects edges between iso-luminant colours that <see cref="SMAAEdgeDetection.Luma"/>
    /// misses, at a small extra cost. Defaults to <see cref="SMAAEdgeDetection.Luma"/>.
    /// </summary>
    public SMAAEdgeDetection EdgeDetectionMode { get; set; } = SMAAEdgeDetection.Luma;

    /// <summary>
    /// Selects a shader-level debug visualisation. Defaults to
    /// <see cref="SMAADebugMode.None"/> (normal output). Changing this does not
    /// require re-initialisation; the matching pre-compiled blend pipeline variant
    /// is selected each frame.
    /// </summary>
    public SMAADebugMode DebugMode { get; set; } = SMAADebugMode.None;

    /// <summary>
    /// Enables diagonal-pattern detection in the weight pass (reference SMAA).
    /// Improves anti-aliasing on near-45° and curved edges. Defaults to <see langword="true"/>.
    /// </summary>
    public bool DiagonalDetection { get; set; } = true;

    /// <summary>
    /// Enables sharp-corner rounding in the weight pass (reference SMAA).
    /// Defaults to <see langword="true"/>.
    /// </summary>
    public bool CornerDetection { get; set; } = true;

    public override string Name => nameof(SMAANode);
    public override Color4 DebugColor => Color.LightGreen;

    protected override bool OnSetup()
    {
        if (ResourceManager is null)
        {
            _logger.LogError("ResourceManager is null during SMAA initialization.");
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

        _areaTex = LoadSMAATextures(_areaTexDX11Name);
        _searchTex = LoadSMAATextures(_searchTexName);
        return CreatePipelines().CheckResult() == ResultCode.Ok;
    }

    /// <inheritdoc />
    protected override bool OnReloadShaders()
    {
        return CreatePipelines() == ResultCode.Ok;
    }

    protected override void OnTeardown()
    {
        ResourceManager?.TextureRepository.Remove(_areaTexDX11Name);
        ResourceManager?.TextureRepository.Remove(_searchTexName);
        _edgePipeline.Dispose();
        _weightPipeline.Dispose();
        _blendPipeline.Dispose();
        _blendDebugEdges.Dispose();
        _blendDebugWeights.Dispose();
        _blendDebugStrength.Dispose();
        base.OnTeardown();
    }

    private TextureRef LoadSMAATextures(string name)
    {
        var assembly = typeof(SMAANode).Assembly;
        using var ddsStream =
            assembly.GetManifestResourceStream(name)
            ?? throw new FileNotFoundException($"Embedded resource '{name}' not found.");

        var textureRepository = ResourceManager!.TextureRepository;
        var textureRef = textureRepository.GetOrCreateFromStream(
            name,
            ddsStream,
            generateMipmaps: false,
            debugName: $"SMAA_{name}"
        );
        if (!textureRef.Valid)
        {
            _logger.LogError("Failed to load SMAA texture '{Name}' from embedded resource.", name);
        }
        return textureRef;
    }

    /// <summary>
    /// Compiles the SMAA GLSL shader and creates three render pipelines,
    /// one per <see cref="SmaaMode"/> specialization constant value.
    /// </summary>
    private ResultCode CreatePipelines()
    {
        if (Context is null)
        {
            _logger.LogError("Render context is null during SMAA pipeline creation.");
            return ResultCode.InvalidState;
        }

        var shaderCompiler = new ShaderCompiler();

        // Compile the shared fragment shader.
        var fsResult = shaderCompiler.CompileFragmentShader(
            GlslUtils.GetEmbeddedGlslShader("Frag/psSmaa.glsl")
        );
        if (!fsResult.Success || fsResult.Source is null)
        {
            _logger.LogError(
                "Failed to compile SMAA fragment shader: {ERRORS}",
                string.Join("\n", fsResult.Errors)
            );
            return ResultCode.CompileError;
        }

        // Compile the shared full-screen-quad vertex shader.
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
            "Smaa_Fragment"
        );

        // Edge-detection pipeline writes to an RG8 intermediate texture.
        Disposer.Replace(
            ref _edgePipeline,
            CreateStagePipeline(
                vs,
                fs,
                SmaaMode.EdgeDetection,
                Format.RG_UN8,
                "Smaa_EdgeDetection"
            )
        );

        // Weight-computation pipeline writes to an RGBA8 intermediate texture.
        Disposer.Replace(
            ref _weightPipeline,
            CreateStagePipeline(
                vs,
                fs,
                SmaaMode.BlendingWeights,
                Format.RGBA_UN8,
                "Smaa_BlendingWeights"
            )
        );

        // Neighbourhood-blending pipeline writes to the same HDR format as all
        // other post-processing effects (the ping-pong colour buffer).
        Disposer.Replace(
            ref _blendPipeline,
            CreateStagePipeline(
                vs,
                fs,
                SmaaMode.NeighbourhoodBlending,
                GraphicsSettings.IntermediateTargetFormat,
                "Smaa_NeighbourhoodBlending"
            )
        );

        // Debug variants of the blend stage (same output format), one per SMAADebugMode.
        Disposer.Replace(
            ref _blendDebugEdges,
            CreateStagePipeline(
                vs,
                fs,
                SmaaMode.NeighbourhoodBlending,
                GraphicsSettings.IntermediateTargetFormat,
                "Smaa_Debug_Edges",
                SMAADebugMode.Edges
            )
        );
        Disposer.Replace(
            ref _blendDebugWeights,
            CreateStagePipeline(
                vs,
                fs,
                SmaaMode.NeighbourhoodBlending,
                GraphicsSettings.IntermediateTargetFormat,
                "Smaa_Debug_Weights",
                SMAADebugMode.Weights
            )
        );
        Disposer.Replace(
            ref _blendDebugStrength,
            CreateStagePipeline(
                vs,
                fs,
                SmaaMode.NeighbourhoodBlending,
                GraphicsSettings.IntermediateTargetFormat,
                "Smaa_Debug_BlendStrength",
                SMAADebugMode.BlendStrength
            )
        );

        if (
            !_edgePipeline.Valid
            || !_weightPipeline.Valid
            || !_blendPipeline.Valid
            || !_blendDebugEdges.Valid
            || !_blendDebugWeights.Valid
            || !_blendDebugStrength.Valid
        )
        {
            _logger.LogError("One or more SMAA pipelines failed to create.");
            return ResultCode.RuntimeError;
        }

        return ResultCode.Ok;
    }

    private RenderPipelineResource CreateStagePipeline(
        ShaderModuleResource vs,
        ShaderModuleResource fs,
        SmaaMode stage,
        Format outputFormat,
        string debugName,
        SMAADebugMode debugMode = SMAADebugMode.None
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
        desc.Colors[0] = ColorAttachment.CreateOpaque(outputFormat);
        desc.WriteSpecInfo(0, (uint)stage);
        desc.WriteSpecInfo(1, (uint)debugMode);
        return Context!.CreateRenderPipeline(desc);
    }

    protected override bool CanRender(in RenderResources res)
    {
        return true;
    }

    protected override void OnSetupRender(in RenderResources res) { }

    protected override bool BeginRender(in RenderResources res)
    {
        return true;
    }

    protected override void EndRender(in RenderResources res) { }

    protected override void OnRender(in RenderResources res)
    {
        Debug.Assert(_edgePipeline.Valid, "SMAA edge pipeline is not valid.");
        Debug.Assert(_weightPipeline.Valid, "SMAA weight pipeline is not valid.");
        Debug.Assert(_blendPipeline.Valid, "SMAA blend pipeline is not valid.");

        var sceneTex = res.Textures[SystemBufferNames.TextureColorF16Target];
        var edgeTex = res.Textures[SystemBufferNames.TextureSmaaEdges];
        var weightTex = res.Textures[SystemBufferNames.TextureSmaaWeights];

        // Texel size – taken from the scene (full-resolution) texture.
        var dims = res.RenderContext.WindowSize;
        float tw = dims.Width > 0 ? 1.0f / dims.Width : 0f;
        float th = dims.Height > 0 ? 1.0f / dims.Height : 0f;

        // ------------------------------------------------------------------
        // Pass 0: Edge detection  scene → edgeTex
        // ------------------------------------------------------------------
        RunSmaaPass(
            _passNameEdgeDetection,
            in res,
            _edgePipeline,
            outputHandle: edgeTex,
            clearOutput: true,
            new SmaaPushConstants
            {
                ColorTextureId = sceneTex.Index,
                ColorSamplerId = _linearSampler,
                AreaTextureId = _areaTex,
                AreaSamplerId = _linearSampler,
                SearchTextureId = _searchTex,
                SearchSamplerId = _linearSampler,
                TexelWidth = tw,
                TexelHeight = th,
                EdgeThreshold = EdgeThreshold,
                EdgeMode = (uint)EdgeDetectionMode,
            },
            dep0: sceneTex
        );

        // ------------------------------------------------------------------
        // Pass 1: Blending-weight computation  edgeTex → weightTex
        // ------------------------------------------------------------------
        RunSmaaPass(
            _passNameBlendingWeights,
            in res,
            _weightPipeline,
            outputHandle: weightTex,
            clearOutput: true,
            new SmaaPushConstants
            {
                EdgeTextureId = edgeTex.Index,
                EdgeSamplerId = _linearSampler,
                AreaTextureId = _areaTex,
                AreaSamplerId = _linearSampler,
                SearchTextureId = _searchTex,
                SearchSamplerId = _linearSampler,
                TexelWidth = tw,
                TexelHeight = th,
                EdgeThreshold = EdgeThreshold,
                DiagDetection = DiagonalDetection ? 1u : 0u,
                CornerDetection = CornerDetection ? 1u : 0u,
            },
            dep0: edgeTex
        );

        res.RenderContext.SwapIntermediateBuffers();
        // ------------------------------------------------------------------
        // Pass 2: Neighbourhood blending  (scene + weights) → writeSlot
        // ------------------------------------------------------------------
        var blendPipeline = DebugMode switch
        {
            SMAADebugMode.Edges => _blendDebugEdges,
            SMAADebugMode.Weights => _blendDebugWeights,
            SMAADebugMode.BlendStrength => _blendDebugStrength,
            _ => _blendPipeline,
        };
        RunSmaaPass(
            _passNameNeighbourhoodBlending,
            in res,
            blendPipeline,
            outputHandle: res.Textures[SystemBufferNames.TextureColorF16Target],
            clearOutput: false,
            new SmaaPushConstants
            {
                ColorTextureId = sceneTex.Index,
                ColorSamplerId = _linearSampler,
                EdgeTextureId = edgeTex.Index,
                EdgeSamplerId = _linearSampler,
                WeightTextureId = weightTex.Index,
                WeightSamplerId = _linearSampler,
                AreaTextureId = _areaTex,
                AreaSamplerId = _linearSampler,
                SearchTextureId = _searchTex,
                SearchSamplerId = _linearSampler,
                TexelWidth = tw,
                TexelHeight = th,
                EdgeThreshold = EdgeThreshold,
            },
            dep0: sceneTex,
            dep1: weightTex
        );
    }

    /// <summary>
    /// Executes one full-screen SMAA pass.
    /// </summary>
    /// <param name="clearOutput">
    /// When <see langword="true"/> the output attachment is cleared to zero before drawing
    /// (required for the edge and weight textures which must start clean each frame).
    /// When <see langword="false"/> a <c>DontCare</c> load op is used (the neighbourhood-blend
    /// output overwrites every pixel unconditionally).
    /// </param>
    private void RunSmaaPass(
        ReadOnlySpan<byte> debugName,
        in RenderResources res,
        RenderPipelineResource pipeline,
        in TextureHandle outputHandle,
        bool clearOutput,
        SmaaPushConstants pc,
        in TextureHandle dep0 = default,
        in TextureHandle dep1 = default
    )
    {
        res.Deps.Clear();
        if (dep0)
            res.Deps.PushTexture(dep0);
        if (dep1)
            res.Deps.PushTexture(dep1);

        res.Pass.Colors[0].LoadOp = clearOutput ? LoadOp.Clear : LoadOp.Load;
        res.Pass.Colors[0].StoreOp = StoreOp.Store;
        res.Pass.Colors[0].ClearColor = new Color4(0f, 0f, 0f, 0f);

        res.Framebuf.Colors[0].Texture = outputHandle;

        var cmdBuffer = res.CmdBuffer;
        cmdBuffer.PushDebugGroupLabel(debugName, DebugColor);
        cmdBuffer.BeginRendering(res.Pass, res.Framebuf, res.Deps);
        cmdBuffer.BindRenderPipeline(pipeline);
        cmdBuffer.BindDepthState(DepthState.Disabled);
        cmdBuffer.PushConstants(pc);
        cmdBuffer.Draw(3);
        cmdBuffer.EndRendering();
        cmdBuffer.PopDebugGroupLabel();
    }

    public override void AddToGraph(RenderGraph graph)
    {
        graph.AddTexture(
            SystemBufferNames.TextureSmaaEdges,
            p =>
                p.Context.Context.CreateTexture2D(
                    Format.RG_UN8,
                    (uint)p.Context.WindowSize.Width,
                    (uint)p.Context.WindowSize.Height,
                    TextureUsageBits.Sampled | TextureUsageBits.Attachment,
                    StorageType.Device,
                    debugName: SystemBufferNames.TextureSmaaEdges
                ),
            dependsOnScreenSize: true
        );

        graph.AddTexture(
            SystemBufferNames.TextureSmaaWeights,
            p =>
                p.Context.Context.CreateTexture2D(
                    Format.RGBA_UN8,
                    (uint)p.Context.WindowSize.Width,
                    (uint)p.Context.WindowSize.Height,
                    TextureUsageBits.Sampled | TextureUsageBits.Attachment,
                    StorageType.Device,
                    debugName: SystemBufferNames.TextureSmaaWeights
                ),
            dependsOnScreenSize: true
        );
        graph.AddPingPongGroup(
            PingPongGroups.ColorF16,
            SystemBufferNames.TextureColorF16A,
            SystemBufferNames.TextureColorF16B
        );

        graph.AddPingPongPass(
            RenderStage.AntiAliasing,
            nameof(SMAANode),
            PingPongGroups.ColorF16,
            extraInputs: [],
            extraOutputs: []
        );
    }
}
