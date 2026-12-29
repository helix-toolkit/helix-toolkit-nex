namespace HelixToolkit.Nex.Rendering.RenderNodes;

public class PrepareNode : RenderNode
{
    public override string Name => nameof(PrepareNode);
    public override Color4 DebugColor => Color.Black;

    private RingFixSizeBuffer<FPConstants>? _constantsBuffer;
    private readonly FastList<BufferHandle> _handles = new(5);

    // Fallback sampler for the environment cubemap when the config does not supply one.
    // Linear + clamp with mipmapping so the environment blur (mip LOD) control works.
    private SamplerRef _defaultEnvSampler = SamplerRef.Null;

    // Depth-comparison sampler for the shadow atlas. Linear filtering gives hardware 2x2 PCF.
    // Reverse-Z: the receiver is lit when its depth is >= the stored occluder depth.
    private static readonly SamplerStateDesc ShadowCompareSampler = new()
    {
        MinFilter = SamplerFilter.Linear,
        MagFilter = SamplerFilter.Linear,
        MipMap = SamplerMip.Disabled,
        WrapU = SamplerWrap.Clamp,
        WrapV = SamplerWrap.Clamp,
        WrapW = SamplerWrap.Clamp,
        DepthCompareEnabled = true,
        DepthCompareOp = CompareOp.GreaterEqual,
        DebugName = "HxShadowCompare",
    };

    private SamplerRef _shadowSampler = SamplerRef.Null;

    protected override bool OnSetup()
    {
        if (Context is null || Renderer is null || ResourceManager is null)
            return false;
        _constantsBuffer = new RingFixSizeBuffer<FPConstants>(
            Context,
            (int)GraphicsSettings.MaxFrameInFlight,
            BufferUsageBits.Storage,
            hostVisible: true,
            debugName: "FPConst"
        );
        _defaultEnvSampler = ResourceManager.SamplerRepository.GetOrCreate(
            SamplerStateDesc.LinearClamp.DebugName,
            SamplerStateDesc.LinearClamp
        );
        _shadowSampler = ResourceManager.SamplerRepository.GetOrCreate(
            ShadowCompareSampler.DebugName,
            ShadowCompareSampler
        );
        return true;
    }

    protected override void OnTeardown()
    {
        Disposer.DisposeAndRemove(ref _constantsBuffer);
        base.OnTeardown();
    }

    protected override bool CanRender(in RenderResources res)
    {
        return !(res.RenderContext.Data is null || _constantsBuffer is null);
    }

    protected override void OnSetupRender(in RenderResources res)
    {
        var context = res.RenderContext!;
        _handles.Clear();
        _handles.Add(context.Data!.NodeInfos.Buffer);
        _handles.Add(context.Data!.MeshInfos.Buffer);
        _handles.Add(context.Data!.PBRPropertiesBuffer.Buffer);
        if (context.Data!.DirectionalLights.Count > 0)
        {
            _handles.Add(context.Data!.DirectionalLights.Buffer);
        }
        if (context.Data!.Lights.Count > 0)
        {
            _handles.Add(context.Data!.Lights.Buffer);
        }
        res.CmdBuffer.Barrier(
            _handles.GetInternalArray().AsSpan(0, _handles.Count),
            BarrierPreset.HostWriteToShaderRW
        );

        var fpData = new FPConstants
        {
            Enabled = context.RenderParams.EnableLightCulling ? 1u : 0,
            TimeMs = context.TimeMs,
            CameraPosition = context.CameraParams.Position,
            InverseViewProjection = context.CameraParams.InvViewProjection,
            ViewProjection = context.CameraParams.ViewProjection,
            View = context.CameraParams.View,
            InverseView = context.CameraParams.InvView,
            ScreenDimensions = new Vector2(context.WindowSize.Width, context.WindowSize.Height),
            DpiScale = context.DpiScale,
            NodeInfoBufferAddress = context.Data!.NodeInfos.GpuAddress,
            MeshInfoBufferAddress = context.Data!.MeshInfos.GpuAddress,
            MaterialBufferAddress = context.Data!.PBRPropertiesBuffer.Buffer.GpuAddress(
                context.Context
            ),
            DirectionalLightsBufferAddress =
                context.Data!.DirectionalLights.Count > 0
                    ? res.Buffers[SystemBufferNames.BufferDirectionalLight]
                        .GpuAddress(context.Context)
                    : 0,
            LightBufferAddress = context.Data!.Lights.GpuAddress,
            LightGridBufferAddress =
                context.Data.Lights.Count > 0
                    ? res.Buffers[SystemBufferNames.BufferLightGrid].GpuAddress(context.Context)
                    : 0,
            LightIndexBufferAddress =
                context.Data.Lights.Count > 0
                    ? res.Buffers[SystemBufferNames.BufferLightIndex].GpuAddress(context.Context)
                    : 0,
            TileCountX = (uint)context.TileCountX,
            TileCountY = (uint)context.TileCountY,
            LightCount = (uint)context.Data.Lights.Count,
            TileSize = context.FPLightConfig.TileSize,
            MaxLightsPerTile = context.FPLightConfig.MaxLightsPerTile,
            PointerRing = context.PointerRing,
            WireframeColor = context.RenderParams.GlobalWireframeColor,
            EnvironmentMap = BuildEnvironmentMapConstants(context, res.Textures),
            Atmosphere = context.SkyAtmosphere.ToConstants(),
            Shadow = BuildShadowConstants(context, res.Textures),
        };

        context.CrossSection.WriteTo(ref fpData);
        _constantsBuffer!.AdvanceAndUpdate(ref fpData);

        res.Buffers[SystemBufferNames.BufferForwardPlusConstants] = _constantsBuffer!.Current;

        res.CmdBuffer.ClearColorImage(
            res.Textures[SystemBufferNames.TextureColorF16A],
            res.RenderContext.RenderParams.BackgroundColor,
            new TextureLayers()
        );
        res.CmdBuffer.ClearColorImage(
            res.Textures[SystemBufferNames.TextureColorF16B],
            res.RenderContext.RenderParams.BackgroundColor,
            new TextureLayers()
        );
        res.CmdBuffer.ClearColorImage(
            res.Textures[SystemBufferNames.TextureEntityId],
            new Color4(0, 0, 0, 0),
            new TextureLayers()
        );
        res.CmdBuffer.ClearDepthStencilImage(res.Textures[SystemBufferNames.TextureDepthF32]);

        // Default TextureColorF16Target to TextureColorF16A so that RenderToFinalNode
        // has a valid source even when PostEffectsNode is absent from the graph.
        res.RenderContext.ResourceSet.Textures[SystemBufferNames.TextureColorF16Target] =
            res.RenderContext.ResourceSet.Textures[SystemBufferNames.TextureColorF16A];
    }

    /// <summary>
    /// Packs the <see cref="EnvironmentMapConfig"/> into the GPU-side sub-struct shared by the
    /// background passes (<see cref="EnvironmentMapNode"/>, the space backdrop of
    /// <see cref="SkyAtmosphereNode"/>) and the PBR image-based lighting.
    /// <para>
    /// Image-based lighting comes from the sky cube baked by <see cref="SkyAtmosphereIblNode"/>
    /// while <see cref="SkyAtmosphereConfig.ShouldBakeImageBasedLighting"/> is set and that node has
    /// baked the cube (no rotation; the sky is world-aligned), otherwise from the environment cubemap with
    /// its intensity and rotation. With neither available, <c>RenderCubeMap</c> is 0 so the PBR
    /// shader skips sampling entirely.
    /// </para>
    /// </summary>
    private EnvironmentMapConstants BuildEnvironmentMapConstants(
        RenderContext context,
        Dictionary<string, TextureHandle> textures
    )
    {
        var config = context.EnvironmentMap;
        var constants = new EnvironmentMapConstants();
        var defaultSamplerIndex = _defaultEnvSampler.GetHandle().Index;

        if (config.HasValidTexture)
        {
            constants.EnvTexIndex = config.Texture.GetHandle().Index;
            constants.SamplerIndex = config.Sampler is { Valid: true }
                ? config.Sampler.GetHandle().Index
                : defaultSamplerIndex;
            constants.Intensity = config.Intensity;
            constants.MipLevel = config.Blur;
            constants.RotationY = config.RotationY;
        }

        var sky = context.SkyAtmosphere;
        if (
            sky.ShouldBakeImageBasedLighting
            && textures.TryGetValue(SystemBufferNames.TextureSkyAtmosphereCube, out var skyCube)
            && skyCube.Valid
            // Only once SkyAtmosphereIblNode has baked this cube; on the very first frame the
            // bake runs after this node, so that frame falls back to the environment cubemap.
            && sky.BakedImageBasedLightingCube == skyCube
        )
        {
            constants.IblTexIndex = skyCube.Index;
            constants.IblSamplerIndex = defaultSamplerIndex;
            constants.IblIntensity = sky.ImageBasedLightingIntensity;
            constants.IblRotationY = 0f;
            constants.RenderCubeMap = 1u;
        }
        else if (config.ShouldRenderCubeMap)
        {
            constants.IblTexIndex = constants.EnvTexIndex;
            constants.IblSamplerIndex = constants.SamplerIndex;
            constants.IblIntensity = config.Intensity;
            constants.IblRotationY = config.RotationY;
            constants.RenderCubeMap = 1u;
        }

        return constants;
    }

    /// <summary>
    /// Fits this frame's shadow cascades (stored on <see cref="RenderContext.ShadowMap"/> for
    /// <see cref="ShadowMapNode"/>) and packs them for the PBR shaders.
    /// <para>
    /// Shadows stay disabled (<c>enabled = 0</c>) unless an enabled <see cref="ShadowMapNode"/> will
    /// write the atlas this frame: otherwise the shaders would sample a stale or uninitialized atlas.
    /// </para>
    /// </summary>
    private ShadowConstants BuildShadowConstants(
        RenderContext context,
        Dictionary<string, TextureHandle> textures
    )
    {
        var config = context.ShadowMap;
        config.ClearCascades();
        var constants = new ShadowConstants();
        if (
            !config.Enabled
            || !config.IsAtlasCurrent
            || !IsShadowMapNodeActive()
            || !textures.TryGetValue(SystemBufferNames.TextureShadowMap, out var shadowMap)
            || !shadowMap.Valid
            || context.Data is null
            || config.LightIndex >= context.Data.DirectionalLights.Count
            || config.LightIndex >= DirectionalLights.MaxLightsCount
        )
        {
            return constants;
        }
        var light = context.Data.DirectionalLights.Lights.GetLights((int)config.LightIndex);
        var count = config.UpdateCascades(context.CameraParams, light.Direction);
        if (count == 0)
        {
            return constants;
        }

        var cascades = config.Cascades;
        Span<float> splits = stackalloc float[ShadowMapConfig.MaxCascades];
        Span<float> texelSizes = stackalloc float[ShadowMapConfig.MaxCascades];
        for (var i = 0; i < ShadowMapConfig.MaxCascades; ++i)
        {
            // Unused slots repeat the last cascade so the shader never selects past cascadeCount.
            var cascade = cascades[Math.Min(i, count - 1)];
            constants.SetLightViewProjection(i, cascade.ViewProjection);
            splits[i] = cascade.SplitFar;
            texelSizes[i] = cascade.TexelWorldSize;
        }
        var maxDistance = cascades[count - 1].SplitFar;
        constants.CascadeSplits = new Vector4(splits[0], splits[1], splits[2], splits[3]);
        constants.CascadeTexelSizes = new Vector4(
            texelSizes[0],
            texelSizes[1],
            texelSizes[2],
            texelSizes[3]
        );
        constants.Enabled = 1u;
        constants.CascadeCount = (uint)count;
        constants.ShadowMapTexIndex = shadowMap.Index;
        constants.ShadowSamplerIndex = _shadowSampler.GetHandle().Index;
        constants.LightIndex = config.LightIndex;
        constants.DepthBias = 0f;
        constants.NormalBias = MathF.Max(config.NormalBias, 0f);
        constants.FilterRadius = MathF.Max(config.Softness, 0f);
        constants.FilterSamples = (uint)config.FilterSamples;
        constants.MaxDistance = maxDistance;
        constants.FadeStart = maxDistance * (1f - Math.Clamp(config.FadeFraction, 0f, 1f));
        constants.Strength = Math.Clamp(config.Strength, 0f, 1f);
        return constants;
    }

    private bool IsShadowMapNodeActive()
    {
        return Renderer is not null
            && Renderer.TryGetRenderNode(nameof(ShadowMapNode), out var node)
            && node is { Enabled: true, IsAttached: true };
    }

    protected override bool BeginRender(in RenderResources res)
    {
        return true;
    }

    protected override void EndRender(in RenderResources res) { }

    protected override void OnRender(in RenderResources res) { }

    public override void AddToGraph(RenderGraph graph)
    {
        graph
            .AddBuffer(SystemBufferNames.BufferForwardPlusConstants, null)
            .AddTexture(
                SystemBufferNames.TextureColorF16A,
                p =>
                    p.Context.Context.CreateTexture2D(
                        GraphicsSettings.IntermediateTargetFormat,
                        (uint)p.Context.WindowSize.Width,
                        (uint)p.Context.WindowSize.Height,
                        TextureUsageBits.Sampled
                            | TextureUsageBits.Attachment
                            | TextureUsageBits.InputAttachment,
                        StorageType.Device,
                        debugName: SystemBufferNames.TextureColorF16A
                    )
            )
            .AddTexture(
                SystemBufferNames.TextureColorF16B,
                p =>
                    p.Context.Context.CreateTexture2D(
                        GraphicsSettings.IntermediateTargetFormat,
                        (uint)p.Context.WindowSize.Width,
                        (uint)p.Context.WindowSize.Height,
                        TextureUsageBits.Sampled
                            | TextureUsageBits.Attachment
                            | TextureUsageBits.InputAttachment,
                        StorageType.Device,
                        debugName: SystemBufferNames.TextureColorF16B
                    )
            )
            .AddTexture(
                SystemBufferNames.TextureDepthF32,
                p =>
                    p.Context.Context.CreateTexture2D(
                        Renderer!.RenderTargetFormats.DepthFormat,
                        (uint)p.Context.WindowSize.Width,
                        (uint)p.Context.WindowSize.Height,
                        TextureUsageBits.Sampled | TextureUsageBits.Attachment,
                        StorageType.Device,
                        debugName: SystemBufferNames.TextureDepthF32
                    )
            )
            .AddTexture(
                SystemBufferNames.TextureEntityId,
                p =>
                    p.Context.Context.CreateTexture2D(
                        Format.RG_F32,
                        (uint)p.Context.WindowSize.Width,
                        (uint)p.Context.WindowSize.Height,
                        TextureUsageBits.Sampled | TextureUsageBits.Attachment,
                        StorageType.Device,
                        debugName: SystemBufferNames.TextureEntityId
                    )
            )
            .AddFinalOutputTexture()
            // Register the stable current-color alias with no build function —
            // its handle is set at runtime by PostEffectsNode (or PrepareNode as a fallback).
            .AddTexture(SystemBufferNames.TextureColorF16Target, null, dependsOnScreenSize: false)
            .AddPass(
                RenderStage.Prepare,
                nameof(PrepareNode),
                inputs: [],
                outputs:
                [
                    new(SystemBufferNames.TextureDepthF32, ResourceType.Texture),
                    new(SystemBufferNames.TextureEntityId, ResourceType.Texture),
                    new(SystemBufferNames.TextureColorF16A, ResourceType.Texture),
                    new(SystemBufferNames.TextureColorF16B, ResourceType.Texture),
                    new(SystemBufferNames.TextureColorF16Target, ResourceType.Texture),
                    new(SystemBufferNames.BufferForwardPlusConstants, ResourceType.Buffer),
                ]
            );
    }
}
