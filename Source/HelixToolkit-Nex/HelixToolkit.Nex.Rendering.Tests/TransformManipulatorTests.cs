using System.Numerics;
using HelixToolkit.Nex.ECS;
using HelixToolkit.Nex.Maths;
using HelixToolkit.Nex.Rendering.Components;
using HelixToolkit.Nex.Rendering.Gizmos;
using HelixToolkit.Nex.Scene;

namespace HelixToolkit.Nex.Rendering.Tests;

/// <summary>
/// Drags targets that are already rotated and scaled. The drag deltas use the world axes.
/// </summary>
[TestClass]
public sealed class TransformManipulatorTests
{
    private static readonly Vector3 Position = new(5, 1, 0);
    private static readonly Vector3 Scale = new(1, 2, 3);

    /// <summary>Turns local x to world y.</summary>
    private static readonly Quaternion QuarterTurn = Quaternion.CreateFromAxisAngle(
        Vector3.UnitZ,
        MathF.PI / 2
    );

    private static Node CreateNode(World world, Quaternion rotation)
    {
        var node = new Node(world, "Target");
        node.Transform.Translation = Position;
        node.Transform.Rotation = rotation;
        node.Transform.Scale = Scale;
        return node;
    }

    private static void AssertNear(Vector3 expected, Vector3 actual, string name = "") =>
        Assert.IsTrue(
            Vector3.Distance(expected, actual) < 1e-4f,
            $"{name}: {actual} instead of {expected}"
        );

    private static Vector3 Rotate(Node node, Vector3 direction) =>
        Vector3.Transform(direction, node.Transform.Rotation);

    private static void AssertUpToDate(Node node, TransformManipulator manipulator)
    {
        foreach (var point in (Vector3[])[Vector3.Zero, Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ])
        {
            AssertNear(
                Vector3.Transform(point, node.Transform.Value),
                Vector3.Transform(point, manipulator.GetTargetTransform()),
                "Matrix"
            );
        }
    }

    [TestMethod]
    [DataRow(GizmoSpace.World, 1f, 0f)]
    [DataRow(GizmoSpace.Local, 0f, 1f)]
    public void DraggingTheXArrow_FollowsThePointer(GizmoSpace space, float x, float y)
    {
        using var world = World.CreateWorld();
        var node = CreateNode(world, QuarterTurn);
        using var gizmos = new GizmoManager();
        var definition = new GizmoDefinition(
            GizmoMode.Translate,
            space,
            new GizmoHandleConfiguration(100, GizmoOcclusionMode.AlwaysOnTop)
        );
        Assert.IsTrue(gizmos.TryCreateGizmo(definition, out var gizmo));
        var entity = world.CreateEntity();
        Assert.IsTrue(gizmos.TrySetGizmo(entity, gizmo));
        Assert.IsTrue(gizmos.BindTarget(gizmo, new TransformManipulator(node)));
        gizmos.UpdateInstance(gizmo, CameraParams.Identity, new Size(100, 100));
        var handle = new GizmoHandleId(GizmoMode.Translate, GizmoAxis.X);
        Assert.IsTrue(gizmos.TryResolvePick(true, (uint)entity.Id, handle, out var pick));
        var axis = new Vector3(x, y, 0);

        Assert.IsTrue(gizmos.BeginDrag(pick, new Ray(Position + axis + Vector3.UnitZ * 10, -Vector3.UnitZ)));
        Assert.IsTrue(gizmos.UpdateDrag(new Ray(Position + axis * 3 + Vector3.UnitZ * 10, -Vector3.UnitZ), out _));

        // The arrow is drawn along the drag axis
        AssertNear(axis, Vector3.TransformNormal(Vector3.UnitX, entity.Get<GizmoDrawInfo>().Orientation));
        AssertNear(Position + axis * 2, node.Transform.Translation);
        AssertNear(Vector3.UnitY, Rotate(node, Vector3.UnitX));
        AssertNear(Scale, node.Transform.Scale);
    }

    [TestMethod]
    public void Rotation_UsesWorldAxisAndKeepsTheRest()
    {
        using var world = World.CreateWorld();
        var node = CreateNode(world, QuarterTurn);
        var manipulator = new TransformManipulator(node);

        for (var i = 0; i < 90; ++i)
        {
            manipulator.ApplyDelta(Matrix4x4.CreateRotationX(MathF.PI / 180));
        }

        // Local x is at world y, which a quarter turn about world x moves to world z
        AssertNear(Vector3.UnitZ, Rotate(node, Vector3.UnitX));
        AssertNear(-Vector3.UnitX, Rotate(node, Vector3.UnitY));
        AssertNear(Scale, node.Transform.Scale);
        AssertNear(Position, node.Transform.Translation);
        AssertUpToDate(node, manipulator);
    }

    [TestMethod]
    public void Scale_AppliesToTheLocalAxisUnderTheHandle()
    {
        using var world = World.CreateWorld();
        var node = CreateNode(world, QuarterTurn);
        var manipulator = new TransformManipulator(node);

        manipulator.ApplyDelta(Matrix4x4.CreateScale(1, 4, 1)); // World y is local x

        AssertNear(new(4, 2, 3), node.Transform.Scale);
        AssertNear(Vector3.UnitY, Rotate(node, Vector3.UnitX));
        AssertNear(Position, node.Transform.Translation);
        AssertUpToDate(node, manipulator);
    }

    [TestMethod]
    public void Scale_AtAnAngleToTheTarget_DoesNotRotateOrBreakIt()
    {
        using var world = World.CreateWorld();
        var rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 4);
        var node = CreateNode(world, rotation);
        var manipulator = new TransformManipulator(node);

        // This would shear the target, which a node transform cannot store
        manipulator.ApplyDelta(Matrix4x4.CreateScale(2, 1, 1));
        manipulator.ApplyDelta(Matrix4x4.CreateTranslation(1, 0, 0));

        var factor = MathF.Sqrt((4 + 1) / 2f);
        AssertNear(new(factor, 2 * factor, 3), node.Transform.Scale);
        AssertNear(Vector3.Transform(Vector3.UnitX, rotation), Rotate(node, Vector3.UnitX));
        AssertNear(Position + Vector3.UnitX, node.Transform.Translation);
        AssertUpToDate(node, manipulator);
    }

    [TestMethod]
    public void MirroredTarget_KeepsItsScale()
    {
        using var world = World.CreateWorld();
        var node = CreateNode(world, QuarterTurn);
        node.Transform.Scale = new Vector3(-1, 2, 3);
        var manipulator = new TransformManipulator(node);

        manipulator.ApplyDelta(Matrix4x4.CreateRotationZ(0.1f));
        manipulator.ApplyDelta(Matrix4x4.CreateRotationZ(-0.1f));

        AssertNear(new(-1, 2, 3), node.Transform.Scale);
        AssertNear(Vector3.UnitY, Rotate(node, Vector3.UnitX));
    }
}
