using HelixToolkit.Nex.Rendering.Gizmos;

namespace HelixToolkit.Nex.Rendering.Components;

/// <summary>
/// ECS component describing one renderable gizmo (Requirement 1).
/// </summary>
/// <remarks>
/// <para>
/// A <see cref="GizmoDrawInfo"/> set on an entity describes a single gizmo as data — its
/// handle set, per-handle shape/axis/color/local-transform, the gizmo origin, and render
/// options — mirroring how <see cref="MeshDrawInfo"/>, <c>LineDrawInfo</c>, and
/// <c>PointDrawInfo</c> describe scene geometry. It carries all the data the render node
/// needs to record draws for every handle without reading interaction state held privately
/// by the <c>GizmoManager</c> (Requirement 1.4).
/// </para>
/// <para>
/// The owning entity id is supplied at draw/pick time from the entity carrying the
/// component, so a pick resolves to <em>(owning entity id, <see cref="GizmoHandleId"/>)</em>
/// (Requirement 1.5). New gizmo types that reuse an existing shader shape id require no new
/// component type — they are simply a different <see cref="Handles"/> set
/// (Requirements 1.3, 8.1). Future per-handle data can be added to <see cref="GizmoHandle"/>
/// without invalidating existing gizmos (Requirement 8.4).
/// </para>
/// </remarks>
public struct GizmoDrawInfo
{
    /// <summary>The transform-manipulation mode this gizmo represents.</summary>
    public GizmoMode Mode { get; set; }

    /// <summary>The reference frame the gizmo operates in.</summary>
    public GizmoSpace Space { get; set; }

    /// <summary>The gizmo origin (pivot) in world space; handles are placed relative to it.</summary>
    public Vector3 Origin { get; set; }

    private Matrix4x4? _orientation;

    /// <summary>
    /// The directions of the gizmo axes in world space: the identity (default) for
    /// <see cref="GizmoSpace.World"/>, the unit axes of the target for <see cref="GizmoSpace.Local"/>.
    /// </summary>
    public Matrix4x4 Orientation
    {
        readonly get => _orientation ?? Matrix4x4.Identity;
        set => _orientation = value;
    }

    /// <summary>Whether handles draw always-on-top (X-ray) or respect scene depth.</summary>
    public GizmoOcclusionMode OcclusionMode { get; set; }

    /// <summary>Desired on-screen handle size in pixels (clamped when applied).</summary>
    public float DesiredPixelSize { get; set; }

    /// <summary>
    /// The handle set for this gizmo. This is a direct reference to the manager's cached handle set
    /// (no per-frame copy): each handle carries its stable <see cref="GizmoHandleId"/> (mode + axis),
    /// shape, axis, base color, and gizmo-local transform. Because the cached set is shared and
    /// immutable, per-instance highlight is not baked into these handles; it is expressed separately
    /// via <see cref="HighlightedHandle"/>. Screen-size scaling is applied in the vertex shader, not
    /// baked here.
    /// </summary>
    public IReadOnlyList<GizmoHandle> Handles { get; set; }

    /// <summary>
    /// The handle to render highlighted for this instance, or <see langword="null"/> when none is
    /// highlighted. This is a per-instance overlay layered on top of the shared, cached
    /// <see cref="Handles"/> set: the render node compares each drawn handle's
    /// <see cref="GizmoHandleId"/> against this value and applies the highlight color for the match,
    /// leaving the cached handle colors untouched.
    /// </summary>
    public GizmoHandleId? HighlightedHandle { get; set; }

    /// <summary>True when this component has a non-empty, drawable handle set.</summary>
    public readonly bool Valid => Handles is { Count: > 0 };
}
