using HelixToolkit.Nex.ECS;
using HelixToolkit.Nex.Geometries;
using HelixToolkit.Nex.Maths;
using HelixToolkit.Nex.Rendering.Components;

namespace HelixToolkit.Nex.Engine.Tests;

[TestClass]
public sealed class MeshPickPositionTests
{
    private static readonly Vector3 Offset = new(10, 20, 30);

    /// <summary>Picks a right triangle at <see cref="Offset"/> in the xy plane.</summary>
    private static Vector3 Pick(float size, Vector3 origin, Vector3 direction)
    {
        using var world = World.CreateWorld();
        var geometry = new Geometry();
        geometry.Vertices.Add(new Vector4(Offset, 1));
        geometry.Vertices.Add(new Vector4(Offset + new Vector3(size, 0, 0), 1));
        geometry.Vertices.Add(new Vector4(Offset + new Vector3(0, size, 0), 1));
        geometry.Indices.Add(0);
        geometry.Indices.Add(1);
        geometry.Indices.Add(2);
        var entity = world.CreateEntity();
        entity.Set(new MeshDrawInfo { Geometry = geometry });
        var ray = new Ray(Offset + origin, Vector3.Normalize(direction));

        Assert.IsTrue(entity.TryGetPickPosition(0, 0, ray, out var position, out var type));

        Assert.AreEqual(PickedGeometryType.Mesh, type);
        return position - Offset;
    }

    private static void AssertNear(Vector3 expected, Vector3 actual, float tolerance = 1e-4f) =>
        Assert.IsTrue(Vector3.Distance(expected, actual) <= tolerance, $"{actual} instead of {expected}");

    [TestMethod]
    public void Hit_ReturnsIntersection() =>
        AssertNear(new(0.25f, 0.25f, 0), Pick(1, new(0.25f, 0.25f, 5), -Vector3.UnitZ));

    [TestMethod]
    [DataRow(0.5f, -0.01f, 0.5f, 0f)] // Next to an edge
    [DataRow(0.51f, 0.51f, 0.5f, 0.5f)] // Next to the diagonal
    [DataRow(-0.01f, -0.01f, 0f, 0f)] // Next to a corner
    public void NearMiss_ReturnsNearestPointOfTriangle(float x, float y, float expectedX, float expectedY) =>
        AssertNear(new(expectedX, expectedY, 0), Pick(1, new(x, y, 5), -Vector3.UnitZ));

    [TestMethod]
    public void TinyTriangle_ReturnsPointOnTriangle() =>
        AssertNear(Vector3.Zero, Pick(5e-4f, new(1e-4f, 1e-4f, 5), -Vector3.UnitZ), 1e-3f);

    [TestMethod]
    public void EdgeOnTriangle_ReturnsPointOnTriangle()
    {
        var position = Pick(1, new(0.2f, -5, 0.01f), Vector3.UnitY);
        Assert.AreEqual(0.2f, position.X, 1e-4f);
        Assert.IsTrue(position.Y is >= 0 and <= 0.8001f, $"{position}");
        Assert.AreEqual(0, position.Z, 1e-4f);
    }
}
