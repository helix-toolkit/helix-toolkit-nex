using HelixToolkit.Nex.Rendering.Components;

namespace HelixToolkit.Nex.Rendering;

/// <summary>
/// Cross-section (clip plane) settings of one <see cref="RenderContext"/> (viewport).
/// <para>
/// Geometry behind any of the planes is cut away. The cut surface of opaque meshes is filled if a
/// <see cref="RenderNodes.CrossSectionCapNode"/> is in the pipeline. The caps are only correct for closed
/// meshes; turn them off for others with <see cref="MeshDrawInfo.HasCrossSectionCap"/>.
/// </para>
/// <para>
/// While a plane is active, back-face culling is off for all opaque meshes, so cuts without a cap show the
/// inside. Single-sided meshes that rely on culling, such as rooms seen from outside, then hide their
/// inside.
/// </para>
/// </summary>
public sealed class CrossSectionConfig
{
    /// <summary>
    /// The maximum number of planes. Must match the array length in <c>ForwardPlusConstants.glsl</c>.
    /// </summary>
    public const int MaxPlanes = 4;

    /// <summary>
    /// The primitive id picked on the cap of plane 0. The caps of the other planes follow it. Must match
    /// <c>CROSS_SECTION_CAP_PRIMITIVE_ID</c> in <c>CrossSectionCap.glsl</c>.
    /// </summary>
    public const uint CapPrimitiveId = 0x1FDFFC;

    private readonly Plane[] _planes = new Plane[MaxPlanes];
    private int _planeCount;

    /// <summary>
    /// Gets or sets a value indicating whether the planes cut the geometry. Defaults to
    /// <see langword="true"/>, so setting a plane is enough.
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Gets a value indicating whether geometry is currently cut.
    /// </summary>
    public bool IsActive => Enabled && _planeCount > 0;

    /// <summary>
    /// Gets the normalized planes in world space. The side the normal points to is kept.
    /// </summary>
    public ReadOnlySpan<Plane> Planes => _planes.AsSpan(0, _planeCount);

    /// <summary>
    /// Gets or sets a value indicating whether the cut surfaces are filled. Needs a
    /// <see cref="RenderNodes.CrossSectionCapNode"/>. Defaults to <see langword="true"/>.
    /// </summary>
    public bool ShowCaps { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether the cut away geometry stops casting shadows. Defaults to
    /// <see langword="false"/>, so the shadows do not change with the planes.
    /// </summary>
    public bool ClipShadows { get; set; }

    /// <summary>
    /// Gets or sets the linear color of the caps, or <see langword="null"/> (default) to use the albedo
    /// of the material of each mesh. Alpha is ignored.
    /// </summary>
    public Color4? CapColor { get; set; }

    /// <summary>
    /// Gets or sets the linear color of the hatch lines. Alpha is ignored.
    /// </summary>
    public Color4 HatchColor { get; set; } = Color.Black;

    /// <summary>
    /// Gets or sets the distance between the hatch lines in device-independent pixels. Defaults to 0,
    /// which draws none.
    /// </summary>
    public float HatchSpacing { get; set; }

    /// <summary>
    /// Gets or sets the width of the hatch lines in device-independent pixels.
    /// </summary>
    public float HatchWidth { get; set; } = 1.5f;

    /// <summary>
    /// Replaces all planes. Only geometry in front of every plane is kept.
    /// </summary>
    /// <param name="planes">Up to <see cref="MaxPlanes"/> planes in world space. They are normalized.</param>
    /// <exception cref="ArgumentException">There are too many planes or one has no valid normal.</exception>
    public void SetPlanes(params ReadOnlySpan<Plane> planes)
    {
        if (planes.Length > MaxPlanes)
        {
            throw new ArgumentException($"At most {MaxPlanes} planes are supported.", nameof(planes));
        }
        foreach (ref readonly var plane in planes)
        {
            var length = plane.Normal.Length();
            if (length <= 0 || !float.IsFinite(length) || !float.IsFinite(plane.D))
            {
                throw new ArgumentException($"{plane} is not a valid plane.", nameof(planes));
            }
        }
        for (var i = 0; i < planes.Length; ++i)
        {
            var scale = 1f / planes[i].Normal.Length();
            _planes[i] = new Plane(planes[i].Normal * scale, planes[i].D * scale);
        }
        _planeCount = planes.Length;
    }

    /// <summary>
    /// Removes all planes.
    /// </summary>
    public void ClearPlanes() => _planeCount = 0;

    /// <summary>
    /// Gets the plane whose cap has the given primitive id.
    /// </summary>
    /// <returns><see langword="false"/> if the primitive is not a cap of a current plane.</returns>
    public bool TryGetCapPlane(uint primitiveId, out Plane plane)
    {
        var index = (long)primitiveId - CapPrimitiveId;
        if (IsActive && index >= 0 && index < _planeCount)
        {
            plane = _planes[index];
            return true;
        }
        plane = default;
        return false;
    }

    internal void WriteTo(ref FPConstants constants)
    {
        constants.ClipPlaneCount = IsActive ? (uint)_planeCount : 0;
        for (var i = 0; i < constants.ClipPlaneCount; ++i)
        {
            constants.SetClipPlanes(i, new Vector4(_planes[i].Normal, _planes[i].D));
        }
    }
}
