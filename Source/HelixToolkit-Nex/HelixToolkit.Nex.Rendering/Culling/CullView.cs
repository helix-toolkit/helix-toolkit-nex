namespace HelixToolkit.Nex.Rendering.Culling;

/// <summary>
/// A view that <see cref="GpuCuller"/> tests draw commands against: a camera, or a light for a
/// shadow map.
/// </summary>
public readonly struct CullView
{
    /// <summary>Gets the view matrix (row-major).</summary>
    public Matrix4x4 View { get; }

    /// <summary>Gets the projection matrix (row-major, reverse-Z).</summary>
    public Matrix4x4 Projection { get; }

    /// <summary>Gets <c>View * Projection</c>.</summary>
    public Matrix4x4 ViewProjection { get; }

    /// <summary>Gets the frustum planes extracted from <see cref="ViewProjection"/>.</summary>
    public BoundingFrustum Frustum { get; }

    /// <summary>
    /// Gets a value indicating whether frustum culling is applied. When <see langword="false"/>,
    /// every enabled draw is made visible (pass-through), which resets the visibility written by an
    /// earlier view.
    /// </summary>
    public bool CullingEnabled { get; init; }

    /// <summary>
    /// Gets the maximum distance from the view origin at which draws stay visible. 0 disables the test.
    /// </summary>
    public float MaxDrawDistance { get; init; }

    /// <summary>
    /// Gets the minimum projected size (radius over view depth) for a draw to stay visible.
    /// 0 disables the test. Only meaningful for perspective views.
    /// </summary>
    public float MinScreenSize { get; init; }

    /// <summary>
    /// Gets a value indicating whether this is a shadow view, in which meshes flagged with
    /// <see cref="DrawStreams.DrawTypeFlags.NoShadowCast"/> are culled.
    /// </summary>
    public bool ShadowCastersOnly { get; init; }

    /// <summary>
    /// Creates a view from its matrices. The frustum is extracted from <c>view * projection</c>.
    /// </summary>
    public CullView(in Matrix4x4 view, in Matrix4x4 projection)
        : this(view, projection, BoundingFrustum.FromViewProjectInversedZ(view * projection)) { }

    /// <summary>
    /// Creates a view from its matrices and an already extracted frustum.
    /// </summary>
    public CullView(in Matrix4x4 view, in Matrix4x4 projection, in BoundingFrustum frustum)
    {
        View = view;
        Projection = projection;
        ViewProjection = view * projection;
        Frustum = frustum;
        CullingEnabled = true;
    }

    /// <summary>
    /// Creates the camera view of a <see cref="RenderContext"/>, reusing its cached frustum.
    /// </summary>
    public static CullView FromCamera(RenderContext context)
    {
        var camera = context.CameraParams;
        return new CullView(camera.View, camera.Projection, context.CameraFrustum);
    }

    /// <summary>
    /// Gets the number of frustum planes to test: 5 when the far plane is at infinity, otherwise 6.
    /// </summary>
    public uint PlaneCount => Frustum.Far.Normal == Vector3.Zero ? 5u : 6u;
}
