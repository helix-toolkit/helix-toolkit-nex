using HelixToolkit.Nex.Scene;

namespace HelixToolkit.Nex.Rendering.Gizmos;

/// <summary>
/// The default <see cref="IGizmoManipulator"/>. Binds to a scene-graph <see cref="Node"/> (including
/// <c>MeshNode</c>) and edits its scale, rotation and translation.
/// </summary>
/// <remarks>
/// <para>
/// The manipulator keeps its own authoritative scale, rotation and translation, seeded from the node's
/// <see cref="Transform"/>. Create a new manipulator after changing the node by other means.
/// </para>
/// <para>
/// Drag deltas use the world axes and the gizmo origin, which is the translation of the target. They are
/// therefore applied after the current rotation and scale, but before the translation.
/// </para>
/// </remarks>
public sealed class TransformManipulator : IGizmoManipulator
{
    private const float OrthonormalTolerance = 1e-6f;

    private readonly Node _target;
    private Vector3 _scale;
    private Quaternion _rotation;
    private Vector3 _translation;

    /// <summary>
    /// Initializes a new <see cref="TransformManipulator"/> bound to <paramref name="target"/>.
    /// </summary>
    /// <param name="target">The scene-graph node (or mesh node) whose transform this edits.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="target"/> is <c>null</c>.</exception>
    public TransformManipulator(Node target)
    {
        _target = target ?? throw new ArgumentNullException(nameof(target));
        ref var transform = ref _target.Transform;
        _scale = transform.Scale;
        _rotation = transform.Rotation;
        _translation = transform.Translation;
    }

    /// <summary>Gets the scene-graph node this manipulator is bound to.</summary>
    public Node Target => _target;

    /// <summary>
    /// Returns the current authoritative target transform for gizmo origin placement.
    /// </summary>
    /// <returns>The current target transform.</returns>
    public Matrix4x4 GetTargetTransform() =>
        Matrix4x4.CreateScale(_scale)
        * Matrix4x4.CreateFromQuaternion(_rotation)
        * Matrix4x4.CreateTranslation(_translation);

    /// <summary>
    /// Applies the drag delta and writes the result back to the bound node, signalling the change.
    /// </summary>
    /// <param name="dragDelta">
    /// The incremental translation, rotation or scale along the world axes, about the gizmo origin.
    /// </param>
    /// <remarks>
    /// Scaling at an angle to the axes of the target would shear it, which a node transform cannot store.
    /// Each axis of the target is then stretched by as much as the delta stretches its direction.
    /// </remarks>
    public void ApplyDelta(in Matrix4x4 dragDelta)
    {
        _translation += dragDelta.Translation;
        if (IsRotation(dragDelta))
        {
            _rotation = Quaternion.Normalize(
                Quaternion.Concatenate(_rotation, Quaternion.CreateFromRotationMatrix(dragDelta))
            );
        }
        else
        {
            _scale *= new Vector3(
                GetStretch(Vector3.UnitX, dragDelta),
                GetStretch(Vector3.UnitY, dragDelta),
                GetStretch(Vector3.UnitZ, dragDelta)
            );
        }
        WriteBack();
    }

    private float GetStretch(Vector3 localAxis, in Matrix4x4 delta) =>
        Vector3.TransformNormal(Vector3.Transform(localAxis, _rotation), delta).Length();

    /// <summary>
    /// Checks if the linear part has no scale. This includes the identity of a translation.
    /// </summary>
    private static bool IsRotation(in Matrix4x4 delta)
    {
        var x = new Vector3(delta.M11, delta.M12, delta.M13);
        var y = new Vector3(delta.M21, delta.M22, delta.M23);
        var z = new Vector3(delta.M31, delta.M32, delta.M33);
        return MathF.Abs(x.LengthSquared() - 1) <= OrthonormalTolerance
            && MathF.Abs(y.LengthSquared() - 1) <= OrthonormalTolerance
            && MathF.Abs(z.LengthSquared() - 1) <= OrthonormalTolerance
            && MathF.Abs(Vector3.Dot(x, y)) <= OrthonormalTolerance
            && MathF.Abs(Vector3.Dot(y, z)) <= OrthonormalTolerance
            && MathF.Abs(Vector3.Dot(z, x)) <= OrthonormalTolerance;
    }

    private void WriteBack()
    {
        ref var transform = ref _target.Transform;
        transform.Scale = _scale;
        transform.Rotation = _rotation;
        transform.Translation = _translation;
        _target.NotifyTransformChanged();
    }
}
