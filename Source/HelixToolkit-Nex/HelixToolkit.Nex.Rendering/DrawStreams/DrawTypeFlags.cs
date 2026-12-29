namespace HelixToolkit.Nex.Rendering.DrawStreams;

/// <summary>
/// Per-draw flags packed into the upper bits of <c>MeshDraw.DrawType</c>, above the
/// <see cref="DrawStreamVariants"/> bits. Unlike variants, these flags do not decide which draw
/// stream a mesh belongs to; they are read by the GPU passes only.
/// </summary>
/// <remarks>Values must match the <c>DRAW_TYPE_*</c> defines in <c>HxHeaders/DrawTypeCheck.glsl</c>.</remarks>
public static class DrawTypeFlags
{
    /// <summary>
    /// The mesh does not cast shadows. Shadow views cull it (<c>DRAW_TYPE_NO_SHADOW_CAST</c>).
    /// </summary>
    public const uint NoShadowCast = 1u << 16;

    /// <summary>
    /// The cross-section planes do not cut the mesh (<c>DRAW_TYPE_NO_CLIP</c>).
    /// </summary>
    public const uint NoClip = 1u << 17;
}
