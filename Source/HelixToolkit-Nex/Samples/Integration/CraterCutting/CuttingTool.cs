using System.Numerics;
using HelixToolkit.Nex.Rendering.Gizmos;

namespace CraterCutting;

/// <summary>
/// Where the tool is. The gizmo moves and rotates it through <see cref="IGizmoManipulator"/>.
/// </summary>
internal sealed class CuttingTool : IGizmoManipulator
{
    public Vector3 Position { get; set; }

    public Quaternion Rotation { get; set; } = Quaternion.Identity;

    public float Size { get; set; } = 1f;

    /// <summary>The direction of the local +Y axis, which is the normal of the plane for a split.</summary>
    public Vector3 Up => Vector3.Transform(Vector3.UnitY, Rotation);

    public Matrix4x4 GetTargetTransform() =>
        Matrix4x4.CreateFromQuaternion(Rotation) * Matrix4x4.CreateTranslation(Position);

    /// <summary>Gets the placement of the tool mesh, including its size.</summary>
    public Matrix4x4 GetMeshTransform() => Matrix4x4.CreateScale(Size) * GetTargetTransform();

    /// <summary>
    /// Applies a drag. The delta uses the world axes, so the rotation goes after the current one.
    /// </summary>
    public void ApplyDelta(in Matrix4x4 dragDelta)
    {
        Position += dragDelta.Translation;
        var delta = Quaternion.CreateFromRotationMatrix(dragDelta);
        Rotation = Quaternion.Normalize(Quaternion.Concatenate(Rotation, delta));
    }
}
