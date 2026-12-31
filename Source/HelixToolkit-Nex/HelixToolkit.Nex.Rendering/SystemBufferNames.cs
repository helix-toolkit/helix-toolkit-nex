namespace HelixToolkit.Nex.Rendering;

public static class SystemBufferNames
{
    public const string FinalOutputTexture = "FinalOutputTex";
    public const string BufferForwardPlusConstants = "BufFPConst";

    /// <summary>
    /// Scene depth buffer. It also has a stencil aspect if a node needs it, see
    /// <see cref="RenderNode.RequiresStencil"/>.
    /// </summary>
    public const string TextureDepthF32 = "TexDepthF32";
    public const string TextureEntityId = "TexEntityId";
    public const string TextureColorF16A = "TexColorF16A";
    public const string TextureColorF16B = "TexColorF16B";

    /// <summary>
    /// A stable logical slot that always resolves to the physical texture containing the most
    /// recently completed color output. <see cref="RenderNodes.PostEffectsNode"/> updates this
    /// alias at the end of its render loop so that downstream passes (e.g. tone mapping to the
    /// final output) can read the correct texture regardless of how many post-effects ran.
    /// </summary>
    public const string TextureColorF16Target = "TexColorF16Target";

    public const string BufferMeshInfo = "BufMeshInfo";
    public const string BufferNodeInfo = "BufNodeInfo";
    public const string BufferMeshDrawPlaceholder = "BufferMeshDraw";

    /// <summary>
    /// Logical placeholder for the skinned vertex buffers written by
    /// <see cref="ComputeNodes.SkinningNode"/>. The buffers themselves are owned by each
    /// <see cref="Skinning"/> and referenced by address from the mesh draw commands.
    /// </summary>
    public const string BufferSkinnedVertices = "BufSkinnedVertices";

    /// <summary>
    /// Logical placeholder for the points written by <see cref="ComputeNodes.PointComputeNode"/>. The buffers
    /// are owned by each <see cref="PointCompute"/> and referenced by address from the point draw commands.
    /// </summary>
    public const string BufferComputedPoints = "BufComputedPoints";

    /// <summary>
    /// Depth atlas (<see cref="Format.Z_F32"/>) written by <see cref="RenderNodes.ShadowMapNode"/>:
    /// the directional shadow cascades side by side horizontally, each
    /// <see cref="ShadowMapConfig.TileResolution"/> texels square (at most
    /// <see cref="ShadowMapConfig.MaxAtlasWidth"/> wide in total).
    /// </summary>
    public const string TextureShadowMap = "TexShadowMap";

    /// <summary>
    /// Logical placeholder that orders <see cref="ComputeNodes.FrustumCullNode"/> after
    /// <see cref="RenderNodes.ShadowMapNode"/>. Both write visibility into the mesh draw buffers,
    /// and the camera cull must be the last writer.
    /// </summary>
    public const string BufferShadowCullPlaceholder = "BufShadowCull";

    /// <summary>
    /// R16F revealage texture for Weighted Blended Order-Independent Transparency (WBOIT).
    /// Initialized to 1 and multiplicatively reduced by each transparent fragment's <c>(1 - alpha)</c>.
    /// </summary>
    public const string TextureWboitRevealage = "TexWboitReveal";

    /// <summary>
    /// RGBA16F cubemap with a full mip chain holding the sky atmosphere baked by
    /// <see cref="RenderNodes.SkyAtmosphereIblNode"/>, used for PBR image-based lighting while
    /// the sky atmosphere is enabled.
    /// </summary>
    public const string TextureSkyAtmosphereCube = "TexSkyAtmosphereCube";
    public const string BufferLightGrid = "BufLightGrid";
    public const string BufferLightIndex = "BufLightIndex";
    public const string BufferDirectionalLight = "BufDirLight";
    public const string BufferLights = "BufLights";
    public const string BufferPBRProperties = "BufPBRProps";

    /// <summary>
    /// Intermediate texture A used by the <see cref="RenderNodes.BloomNode"/> effect for the
    /// brightness-extract output and the final blurred result.
    /// Allocated at a reduced resolution determined by <c>Bloom.DownsampleFactor</c>
    /// (default: quarter of screen size).
    /// </summary>
    public const string TextureBloomA = "TexBloomA";

    /// <summary>
    /// Intermediate texture B used by the <see cref="RenderNodes.BloomNode"/> effect as the
    /// horizontal-blur target during the ping-pong blur passes.
    /// Allocated at a reduced resolution determined by <c>Bloom.DownsampleFactor</c>
    /// (default: quarter of screen size).
    /// </summary>
    public const string TextureBloomB = "TexBloomB";

    /// <summary>
    /// Single-channel (R8) silhouette mask written by
    /// <see cref="PostEffects.BorderHighlightPostEffect"/> during its first pass.
    /// White pixels mark pixels covered by a highlighted mesh; black pixels are
    /// background.  The effect's composite pass reads this texture to detect and
    /// draw the outline.
    /// </summary>
    public const string TextureHighlightMask = "TexHighlightMask";

    /// <summary>
    /// Two-channel (RG8) edge mask written by the SMAA edge-detection pass.
    /// R = horizontal edge, G = vertical edge.  Allocated at full screen resolution.
    /// </summary>
    public const string TextureSmaaEdges = "TexSmaaEdges";

    /// <summary>
    /// Four-channel (RGBA8) blending-weight texture written by the SMAA
    /// blending-weight pass.  Stores per-pixel MLAA blend weights in the
    /// (left, right, top, bottom) layout.  Allocated at full screen resolution.
    /// </summary>
    public const string TextureSmaaWeights = "TexSmaaWeights";

    /// <summary>
    /// Single-channel (R16F) ambient-occlusion texture written by
    /// <see cref="PostEffects.SsaoPostEffect"/> during its occlusion pass.
    /// Stores the per-pixel occlusion factor in <c>[0, 1]</c>.  Allocated at full or
    /// half screen resolution depending on <c>Ssao.HalfResolution</c>.
    /// </summary>
    public const string TextureSsaoAO = "TexSsaoAO";

    /// <summary>
    /// Single-channel (R16F) scratch target used by <see cref="PostEffects.SsaoPostEffect"/>
    /// as the ping-pong destination for the separable edge-aware blur passes.
    /// Allocated at the same resolution as <see cref="TextureSsaoAO"/>.
    /// </summary>
    public const string TextureSsaoBlur = "TexSsaoBlur";

    /// <summary>
    /// GPU buffer holding <c>BillboardDrawData</c> structs written by the billboard expansion
    /// compute shader and read by the billboard vertex shader.
    /// </summary>
    public const string BufferBillboardDrawData = "BufBillboardDrawData";

    /// <summary>
    /// GPU buffer holding <c>BillboardDrawIndirectArgs</c> for the billboard rendering draw call.
    /// The compute shader atomically increments <c>instanceCount</c>.
    /// </summary>
    public const string BufferBillboardIndirectArgs = "BufBillboardIndirectArgs";
}

/// <summary>
/// Well-known names for ping-pong texture groups registered with <see cref="RenderGraph.AddPingPongGroup"/>.
/// </summary>
public static class PingPongGroups
{
    /// <summary>
    /// The main HDR color ping-pong pair: <see cref="SystemBufferNames.TextureColorF16A"/>
    /// and <see cref="SystemBufferNames.TextureColorF16B"/>.
    /// </summary>
    public const string ColorF16 = "PingPong_ColorF16";
}
