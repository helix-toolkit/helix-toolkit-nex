using System.Numerics;
using HelixToolkit.Nex.Rendering.Gizmos;

namespace CrossSection;

/// <summary>
/// An editable section plane. Its local +Z axis is the plane normal, which points to the side that is
/// kept. The gizmo moves and rotates it through <see cref="IGizmoManipulator"/>.
/// </summary>
internal sealed class SectionPlane(string name, Vector3 normal, bool enabled) : IGizmoManipulator
{
    public string Name { get; } = name;

    public bool Enabled = enabled;

    public Vector3 Origin { get; private set; }

    public Quaternion Rotation { get; private set; } = RotationTo(normal);

    public Vector3 Normal => Vector3.Transform(Vector3.UnitZ, Rotation);

    /// <summary>Gets or sets the distance of the plane from the world origin along its normal.</summary>
    public float Offset
    {
        get => Vector3.Dot(Origin, Normal);
        set => Origin += Normal * (value - Offset);
    }

    public Plane ToPlane() => new(Normal, -Offset);

    /// <summary>Moves the plane back to the world origin and turns it to the given normal.</summary>
    public void Align(Vector3 normal)
    {
        Origin = Vector3.Zero;
        Rotation = RotationTo(normal);
    }

    /// <summary>Keeps the other side of the plane.</summary>
    public void Flip() =>
        Rotation = Quaternion.Normalize(
            Rotation * Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI)
        );

    public Matrix4x4 GetTargetTransform() =>
        Matrix4x4.CreateFromQuaternion(Rotation) * Matrix4x4.CreateTranslation(Origin);

    /// <summary>
    /// Applies a drag. The delta uses the world axes, so the rotation goes after the current one.
    /// </summary>
    public void ApplyDelta(in Matrix4x4 dragDelta)
    {
        Origin += dragDelta.Translation;
        var delta = Quaternion.CreateFromRotationMatrix(dragDelta);
        Rotation = Quaternion.Normalize(Quaternion.Concatenate(Rotation, delta));
    }

    private static Quaternion RotationTo(Vector3 normal)
    {
        var axis = Vector3.Cross(Vector3.UnitZ, normal);
        if (axis.LengthSquared() < 1e-8f)
        {
            axis = Vector3.UnitY; // Same or opposite direction
        }
        return Quaternion.CreateFromAxisAngle(
            Vector3.Normalize(axis),
            MathF.Acos(Math.Clamp(normal.Z, -1f, 1f))
        );
    }
}
