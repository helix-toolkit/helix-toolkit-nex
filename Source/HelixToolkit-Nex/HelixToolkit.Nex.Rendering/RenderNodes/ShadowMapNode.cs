using HelixToolkit.Nex.Rendering.ComputeNodes;
using HelixToolkit.Nex.Rendering.Culling;

namespace HelixToolkit.Nex.Rendering.RenderNodes;

/// <summary>
/// Renders the cascaded shadow map of one directional light (see <see cref="RenderContext.ShadowMap"/>).
/// <para>
/// Runs in <see cref="RenderStage.Prepare"/> after <see cref="PrepareNode"/> (which fits the cascades
/// and uploads the frame constants) and <see cref="SkinningNode"/> (so deformed meshes cast their
/// current pose), and before <see cref="FrustumCullNode"/>. For each cascade it:
/// <list type="number">
/// <item>GPU-culls the opaque mesh streams against the cascade's light frustum, keeping only shadow
/// casters (<see cref="Components.MeshDrawInfo.CastShadow"/>);</item>
/// <item>draws the visible casters depth-only into the cascade's tile of the shadow atlas.</item>
/// </list>
/// Culling writes visibility in place into the shared draw buffers, so each cascade is culled right
/// before it is drawn, and <see cref="FrustumCullNode"/> re-culls for the camera afterwards. If the
/// camera cull is disabled, this node restores pass-through visibility itself.
/// </para>
/// <para>
/// Alpha-masked, transparent, line and point geometry does not cast shadows.
/// </para>
/// </summary>
public sealed class ShadowMapNode : RenderNode
{
    /// <summary>
    /// The depth format of the shadow atlas.
    /// </summary>
    public const Format ShadowMapFormat = Format.Z_F32;

    private static readonly ILogger _logger = LogManager.Create<ShadowMapNode>();

    // One cull per cascade, plus the pass-through restore when the camera cull is disabled. Only sizes
    // the rings up front: they grow when several viewports render per submit.
    private const int MaxCullViewsPerFrame = ShadowMapConfig.MaxCascades + 1;

    private RenderPipelineResource _pipeline = RenderPipelineResource.Null;
    private GpuCuller? _culler;
    private RingFixSizeBuffer<FPConstants>? _cascadeConstants;
    private RenderGraph? _graph;
    private readonly DepthState _depthState = new()
    {
        CompareOp = CompareOp.GreaterEqual,
        IsDepthWriteEnabled = true,
        IsDepthBiasEnabled = true,
    };

    public override string Name => nameof(ShadowMapNode);

    public override Color4 DebugColor => Color.DimGray;

    /// <summary>
    /// Adds the shadow atlas to the dependencies of a pass that shades with the PBR shaders, so it is
    /// transitioned for sampling. No-op while shadows are inactive this frame.
    /// </summary>
    public static void PushShadowMapDependency(in RenderResources res)
    {
        if (
            res.RenderContext.ShadowMap.ActiveCascadeCount > 0
            && res.Textures.TryGetValue(SystemBufferNames.TextureShadowMap, out var shadowMap)
            && shadowMap.Valid
        )
        {
            res.Deps.PushTexture(shadowMap);
        }
    }

    protected override bool OnSetup()
    {
        if (Context is null || Renderer is null)
        {
            _logger.LogError("Context or renderer is null, cannot set up ShadowMapNode.");
            return false;
        }
        _culler = new GpuCuller(Context, MaxCullViewsPerFrame, "ShadowCullConst");
        _cascadeConstants = new RingFixSizeBuffer<FPConstants>(
            Context,
            (int)GraphicsSettings.MaxFrameInFlight * ShadowMapConfig.MaxCascades,
            BufferUsageBits.Storage,
            hostVisible: true,
            debugName: "ShadowFPConst"
        );
        if (CreatePipeline() is not { } pipeline)
        {
            return false;
        }
        Disposer.Replace(ref _pipeline, pipeline);
        return _pipeline.Valid;
    }

    /// <inheritdoc />
    protected override bool OnReloadShaders()
    {
        if (CreatePipeline() is not { } pipeline)
        {
            return false;
        }
        try
        {
            _culler?.CreatePipelines();
        }
        catch
        {
            pipeline.Dispose();
            throw;
        }
        Disposer.Replace(ref _pipeline, pipeline);
        return _pipeline.Valid;
    }

    protected override void OnTeardown()
    {
        _pipeline.Dispose();
        Disposer.DisposeAndRemove(ref _culler);
        Disposer.DisposeAndRemove(ref _cascadeConstants);
        _graph = null;
        base.OnTeardown();
    }

    protected override bool CanRender(in RenderResources res)
    {
        var context = res.RenderContext;
        var config = context.ShadowMap;
        if (context.Data is null || !config.Enabled)
        {
            return false;
        }
        if (!config.IsAtlasCurrent)
        {
            // Resolution or cascade count changed: reallocate the atlas. PrepareNode keeps shadows
            // disabled until the new atlas is in place.
            _graph?.Invalidate();
            return false;
        }
        return config.ActiveCascadeCount > 0
            && res.Textures.TryGetValue(SystemBufferNames.TextureShadowMap, out var shadowMap)
            && shadowMap.Valid;
    }

    protected override void OnSetupRender(in RenderResources res) { }

    // Each cascade needs its own cull dispatches, which cannot be recorded inside a rendering scope,
    // so OnRender begins and ends one rendering per cascade.
    protected override bool BeginRender(in RenderResources res) => true;

    protected override void EndRender(in RenderResources res) { }

    protected override void OnRender(in RenderResources res)
    {
        var context = res.RenderContext;
        var data = context.Data!;
        var cmd = res.CmdBuffer;
        var config = context.ShadowMap;
        var cascades = config.Cascades;
        var shadowMap = res.Textures[SystemBufferNames.TextureShadowMap];
        var tile = config.AllocatedResolution;
        var streams = data.MeshDrawStreams.GetStreams(DrawStreamType.Opaque);
        var hasCasters = streams.HasAny();

        _depthState.DepthBiasConstantFactor = -MathF.Abs(config.DepthBias);
        _depthState.DepthBiasSlopeFactor = -MathF.Abs(config.SlopeScaledDepthBias);

        var fpConst = new FPConstants
        {
            NodeInfoBufferAddress = data.NodeInfos.GpuAddress,
            MeshInfoBufferAddress = data.MeshInfos.GpuAddress,
            MaterialBufferAddress = data.PBRPropertiesBuffer.Buffer.GpuAddress(context.Context),
            TimeMs = context.TimeMs,
            DpiScale = context.DpiScale,
            ScreenDimensions = new Vector2(tile, tile),
        };
        if (context.CrossSection.ClipShadows)
        {
            context.CrossSection.WriteTo(ref fpConst);
        }

        for (var c = 0; c < cascades.Length; ++c)
        {
            ref readonly var cascade = ref cascades[c];
            if (hasCasters)
            {
                CullCascade(in res, in cascade);
            }

            fpConst.View = cascade.View;
            fpConst.ViewProjection = cascade.ViewProjection;
            Matrix4x4.Invert(cascade.View, out var inverseView);
            Matrix4x4.Invert(cascade.ViewProjection, out var inverseViewProjection);
            fpConst.InverseView = inverseView;
            fpConst.InverseViewProjection = inverseViewProjection;
            fpConst.CameraPosition = inverseView.Translation;
            _cascadeConstants!.AdvanceAndUpdate(ref fpConst);

            res.Framebuf.DepthStencil.Texture = shadowMap;
            // The first cascade clears the whole atlas (reverse-Z: far = 0).
            res.Pass.Depth.LoadOp = c == 0 ? LoadOp.Clear : LoadOp.Load;
            res.Pass.Depth.StoreOp = StoreOp.Store;
            res.Pass.Depth.ClearDepth = 0f;
            res.Pass.DepthState = _depthState;
            res.Deps.Clear();
            res.Deps.PushBuffer(_cascadeConstants.Buffer);

            cmd.BeginRendering(res.Pass, res.Framebuf, res.Deps);
            // Cascades sit side by side in one row. Keep Y = 0: BindViewport flips Y around the
            // viewport height, which is only correct for a zero Y offset.
            cmd.BindViewport(new ViewportF((float)c * tile, 0, tile, tile, 0f, 1f));
            cmd.BindScissorRect(new ScissorRect((uint)c * tile, 0, tile, tile));
            if (hasCasters)
            {
                using var _ = context.EnableExternalPipelineScoped();
                cmd.BindRenderPipeline(_pipeline);
                context.Statistics.DrawCalls += MeshRenderHelper.Render(
                    in res,
                    _cascadeConstants.GpuAddress,
                    streams,
                    MaterialPassType.Opaque
                );
            }
            cmd.EndRendering();
        }

        if (hasCasters)
        {
            // The camera cull (or the restore below) overwrites the visibility the shadow draws read.
            BarrierStreams(cmd, streams, GpuCuller.DrawReadToCullWrite);
            if (!IsCameraCullActive())
            {
                RestoreVisibility(in res);
            }
        }
    }

    private void CullCascade(in RenderResources res, in ShadowCascade cascade)
    {
        var context = res.RenderContext;
        var cmd = res.CmdBuffer;
        var streams = context.Data!.MeshDrawStreams.GetStreams(DrawStreamType.Opaque);
        // Earlier draws must finish reading visibility before this cull rewrites it: the previous
        // cascade's, or for the first cascade, those of another viewport recorded into the same
        // command buffer.
        BarrierStreams(cmd, streams, GpuCuller.DrawReadToCullWrite);
        _culler!.SetView(
            context,
            new CullView(cascade.View, cascade.Projection) { ShadowCastersOnly = true }
        );
        res.Deps.Clear();
        res.Deps.PushBuffer(_culler.ConstantsBuffer);
        foreach (var stream in streams)
        {
            if (stream.Count == 0)
            {
                continue;
            }
            using var _ = res.Deps.PushBufferScoped(stream.Buffer);
            _culler.Cull(context, cmd, stream, res.Deps);
        }
        foreach (var stream in streams)
        {
            if (stream.Count == 0)
            {
                continue;
            }
            // Indirect arguments and the visible-instance indices read by the vertex shader.
            stream.Barrier(cmd, BarrierPreset.WriteToIndirectDrawRead, force: true);
            stream.Barrier(cmd, BarrierPreset.ComputeWriteToShaderRW, force: true);
        }
    }

    /// <summary>
    /// Makes every opaque draw visible again (pass-through cull), for when the camera
    /// <see cref="FrustumCullNode"/> is disabled and would otherwise leave the last cascade's
    /// visibility in the draw buffers.
    /// </summary>
    private void RestoreVisibility(in RenderResources res)
    {
        var context = res.RenderContext;
        var camera = context.CameraParams;
        _culler!.SetView(
            context,
            new CullView(camera.View, camera.Projection, context.CameraFrustum)
            {
                CullingEnabled = false,
            }
        );
        res.Deps.Clear();
        res.Deps.PushBuffer(_culler.ConstantsBuffer);
        foreach (var stream in context.Data!.MeshDrawStreams.GetStreams(DrawStreamType.Opaque))
        {
            if (stream.Count == 0)
            {
                continue;
            }
            using var _ = res.Deps.PushBufferScoped(stream.Buffer);
            _culler.Cull(context, res.CmdBuffer, stream, res.Deps);
        }
    }

    private static void BarrierStreams(
        ICommandBuffer cmd,
        in DrawStreamEnumerable<MeshDraw> streams,
        in BarrierDescriptor barrier
    )
    {
        foreach (var stream in streams)
        {
            if (stream.Count > 0)
            {
                cmd.Barrier(stream.Buffer, in barrier, force: true);
            }
        }
    }

    private bool IsCameraCullActive()
    {
        return Renderer is not null
            && Renderer.TryGetRenderNode(nameof(FrustumCullNode), out var node)
            && node is { Enabled: true, IsAttached: true };
    }

    private RenderPipelineResource? CreatePipeline()
    {
        var shaderCompiler = new ShaderCompiler();
        var result = shaderCompiler.CompileVertexShader(
            GlslUtils.GetEmbeddedGlslShader("Vert.vsMainTemplate")
        );
        if (!result.Success)
        {
            _logger.LogError("Failed to compile shadow vertex shader: {ERRORS}", result.Errors);
            return null;
        }
        // Same depth-only vertex shader as the depth pre-pass: it reads viewProjection from the
        // per-cascade FPConstants.
        using var vs = Renderer!.ShaderRepository.GetOrCreateFromGlsl(
            ShaderStage.Vertex,
            result.Source!,
            [
                new ShaderDefine(BuildFlags.EXCLUDE_MESH_PROPS),
                new ShaderDefine(BuildFlags.DEPTH_PREPASS),
            ],
            "ShadowMap_VS"
        );
        return Context!.CreateRenderPipeline(
            new RenderPipelineDesc
            {
                VertexShader = vs,
                DebugName = "ShadowMap",
                // No face culling: open and single-sided meshes still cast shadows.
                CullMode = CullMode.None,
                FrontFaceWinding = WindingMode.CCW,
                DepthFormat = ShadowMapFormat,
                Topology = Topology.Triangle,
            }
        );
    }

    public override void AddToGraph(RenderGraph graph)
    {
        _graph = graph;
        graph
            .AddTexture(
                SystemBufferNames.TextureShadowMap,
                p =>
                {
                    var config = p.Context.ShadowMap;
                    // Tiles side by side, kept within MaxAtlasWidth and the device's image limit.
                    config.DeviceMaxImageDimension2D = p.Context.Context.GetMaxImageDimension2D();
                    var resolution = config.TileResolution;
                    var cascadeCount = config.CascadeCount;
                    var texture = p.Context.Context.CreateTexture2D(
                        ShadowMapFormat,
                        resolution * (uint)cascadeCount,
                        resolution,
                        TextureUsageBits.Sampled | TextureUsageBits.Attachment,
                        StorageType.Device,
                        debugName: SystemBufferNames.TextureShadowMap
                    );
                    config.AllocatedResolution = resolution;
                    config.AllocatedCascadeCount = cascadeCount;
                    return texture;
                },
                dependsOnScreenSize: false
            )
            .AddPass(
                RenderStage.Prepare,
                nameof(ShadowMapNode),
                inputs:
                [
                    // After PrepareNode (frame constants, cascades) and SkinningNode (deformed poses).
                    new(SystemBufferNames.BufferForwardPlusConstants, ResourceType.Buffer),
                    new(SystemBufferNames.BufferSkinnedVertices, ResourceType.Buffer),
                    new(SystemBufferNames.BufferMeshInfo, ResourceType.Buffer),
                ],
                outputs:
                [
                    new(SystemBufferNames.TextureShadowMap, ResourceType.Texture),
                    // Orders FrustumCullNode after this node.
                    new(SystemBufferNames.BufferShadowCullPlaceholder, ResourceType.Buffer),
                ]
            );
    }
}
