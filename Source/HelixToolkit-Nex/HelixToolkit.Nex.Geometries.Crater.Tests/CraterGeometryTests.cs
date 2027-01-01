using HelixToolkit.Nex.Graphics.Mock;

namespace HelixToolkit.Nex.Geometries.Tests;

[TestClass]
public sealed class CraterGeometryTests
{
    private const float Tolerance = 1e-3f;

    private static Geometry CreateBox(float size = 2, bool tangents = false)
    {
        var builder = new MeshBuilder(true, true, tangents);
        builder.AddBox(Vector3.Zero, size, size, size);
        return builder.ToGeometry();
    }

    private static Geometry CreateSphere(float radius)
    {
        var builder = new MeshBuilder(true, true);
        builder.AddSphere(Vector3.Zero, radius, 32, 16);
        return builder.ToGeometry();
    }

    /// <summary>Positive only if the triangles face outwards.</summary>
    private static float Volume(Geometry geometry)
    {
        var sum = 0f;
        for (var i = 0; i < geometry.Indices.Count; i += 3)
        {
            var (a, b, c) = Triangle(geometry, i);
            sum += Vector3.Dot(a, Vector3.Cross(b, c)) / 6f;
        }
        return sum;
    }

    private static (Vector3 A, Vector3 B, Vector3 C) Triangle(Geometry geometry, int start)
    {
        return (
            geometry.Vertices[(int)geometry.Indices[start]].ToVector3(),
            geometry.Vertices[(int)geometry.Indices[start + 1]].ToVector3(),
            geometry.Vertices[(int)geometry.Indices[start + 2]].ToVector3()
        );
    }

    private static void AssertRenderable(Geometry geometry)
    {
        Assert.IsNotEmpty(geometry.Indices);
        Assert.HasCount(geometry.Vertices.Count, geometry.VertexProps);
        Assert.IsTrue(geometry.Indices.All(i => i < geometry.Vertices.Count));
        Assert.IsTrue(geometry.Vertices.All(v => v.W == 1f));
        for (var i = 0; i < geometry.Indices.Count; i += 3)
        {
            var (a, b, c) = Triangle(geometry, i);
            var face = Vector3.Cross(b - a, c - a);
            if (face.Length() < 1e-5f)
            {
                continue;
            }
            for (var k = 0; k < 3; ++k)
            {
                var normal = geometry.VertexProps[(int)geometry.Indices[i + k]].Normal;
                Assert.AreEqual(1f, normal.Length(), 0.01f);
                Assert.IsGreaterThan(0f, Vector3.Dot(normal, face), "The normal points into the surface.");
            }
        }
    }

    [TestMethod]
    public void RoundTrip_KeepsAttributes()
    {
        using var box = CreateBox(tangents: true);
        for (var i = 0; i < box.Vertices.Count; ++i)
        {
            box.VertexColors.Add(new Vector4(i / 100f, 0.5f, 0.25f, 1f));
        }

        using var mesh = box.ToCraterMesh();
        using var result = mesh.ToGeometry();

        CollectionAssert.AreEqual(box.Vertices.ToArray(), result.Vertices.ToArray());
        CollectionAssert.AreEqual(box.Indices.ToArray(), result.Indices.ToArray());
        CollectionAssert.AreEqual(box.VertexColors.ToArray(), result.VertexColors.ToArray());
        for (var i = 0; i < box.VertexProps.Count; ++i)
        {
            Assert.AreEqual(box.VertexProps[i].Normal, result.VertexProps[i].Normal);
            Assert.AreEqual(box.VertexProps[i].TexCoord, result.VertexProps[i].TexCoord);
            Assert.AreEqual(box.VertexProps[i].Tangent, result.VertexProps[i].Tangent);
        }
        Assert.AreEqual(new Vector3(1), result.BoundingBoxLocal.Maximum);
    }

    [TestMethod]
    public void ToCraterMesh_WithoutIndices_UsesVertexOrder()
    {
        using var geometry = new Geometry(
            [new(0, 0, 0, 1), new(1, 0, 0, 1), new(0, 1, 0, 1)],
            Topology.Triangle
        );
        using var mesh = geometry.ToCraterMesh();
        CollectionAssert.AreEqual(new uint[] { 0, 1, 2 }, mesh.Indices.ToArray());
        Assert.IsNull(mesh.Normals);
    }

    [TestMethod]
    public void ToCraterMesh_OtherTopology_Throws()
    {
        using var geometry = new Geometry(Topology.Line);
        Assert.ThrowsExactly<ArgumentException>(() => geometry.ToCraterMesh());
    }

    [TestMethod]
    public void Booleans_GiveExpectedVolumes()
    {
        using var box = CreateBox();
        using var tool = CreateBox();
        var place = Matrix4x4.CreateTranslation(1, 0, 0);

        using var difference = box.Subtract(tool, place);
        using var union = box.Union(tool, place);
        using var common = box.Intersect(tool, place);

        Assert.AreEqual(4f, Volume(difference), Tolerance);
        Assert.AreEqual(12f, Volume(union), Tolerance);
        Assert.AreEqual(4f, Volume(common), Tolerance);
        Assert.AreEqual(0f, difference.BoundingBoxLocal.Maximum.X, Tolerance);
        AssertRenderable(difference);
        AssertRenderable(union);
        AssertRenderable(common);
        Assert.AreEqual(8f, Volume(box), Tolerance);
    }

    [TestMethod]
    public void Subtract_CurvedTool_HasOutwardNormals()
    {
        using var box = CreateBox();
        using var ball = CreateSphere(1.2f);
        using var result = box.Subtract(ball);
        AssertRenderable(result);
        Assert.IsLessThan(8f, Volume(result));
    }

    [TestMethod]
    public void Subtract_OnlyOneHasNormals_StaysRenderable()
    {
        using var box = CreateBox();
        using var tool = CreateBox();
        tool.VertexProps.Clear();
        using var result = box.Subtract(tool, Matrix4x4.CreateTranslation(1, 0.5f, 0));
        AssertRenderable(result);
    }

    [TestMethod]
    public void Subtract_Everything_IsEmpty()
    {
        using var box = CreateBox();
        using var tool = CreateBox(4);
        using var result = box.Subtract(tool);
        Assert.IsEmpty(result.Indices);
    }

    [TestMethod]
    public void EmptyGeometry_HasNoVolume()
    {
        using var box = CreateBox();
        using var tool = CreateBox(4);
        using var empty = box.Subtract(tool);
        Assert.IsEmpty(empty.Vertices);

        using var subtracted = box.Subtract(empty);
        Assert.AreEqual(8f, Volume(subtracted), Tolerance);
        AssertRenderable(subtracted);
        using var united = box.Union(empty);
        Assert.AreEqual(8f, Volume(united), Tolerance);
        using var placed = empty.Union(box, Matrix4x4.CreateRotationZ(0.5f) * Matrix4x4.CreateTranslation(5, 0, 0));
        Assert.AreEqual(8f, Volume(placed), Tolerance);
        Assert.IsGreaterThan(3f, placed.BoundingBoxLocal.Minimum.X);
        AssertRenderable(placed);

        foreach (
            var result in new[]
            {
                empty.Subtract(box),
                empty.Union(empty),
                box.Intersect(empty),
                empty.Intersect(box),
                empty.Repair(),
                empty.Simplify(0.5),
            }
        )
        {
            Assert.IsEmpty(result.Vertices);
            Assert.IsEmpty(result.Indices);
            result.Dispose();
        }
        Assert.AreEqual((null, null), empty.Split(new Plane(1, 0, 0, 0)));
    }

    [TestMethod]
    public void EmptyGeometry_OtherTopology_Throws()
    {
        using var box = CreateBox();
        using var line = new Geometry(Topology.Line);
        Assert.ThrowsExactly<ArgumentException>(() => box.Subtract(line));
        Assert.ThrowsExactly<ArgumentException>(() => line.Repair());
    }

    private static void AssertTangents(Geometry geometry)
    {
        foreach (var prop in geometry.VertexProps)
        {
            var tangent = prop.Tangent.ToVector3();
            Assert.AreEqual(1f, tangent.Length(), 0.01f);
            Assert.AreEqual(0f, Vector3.Dot(tangent, prop.Normal), 0.02f);
            Assert.AreEqual(1f, MathF.Abs(prop.Tangent.W));
        }
    }

    [TestMethod]
    [DataRow(true, true)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    public void Booleans_KeepOrGenerateTangents(bool bodyTangents, bool toolTangents)
    {
        using var body = CreateBox(tangents: bodyTangents);
        using var tool = CreateBox(tangents: toolTangents);
        var place = Matrix4x4.CreateRotationZ(0.3f) * Matrix4x4.CreateTranslation(1, 0.5f, 0);
        using var difference = body.Subtract(tool, place);
        using var union = body.Union(tool, place);
        using var common = body.Intersect(tool, place);
        AssertTangents(difference);
        AssertTangents(union);
        AssertTangents(common);
    }

    [TestMethod]
    public void SplitAndSimplify_HaveTangents()
    {
        using var box = CreateBox(tangents: true);
        var (front, back) = box.Split(new Plane(1, 0, 0, 0));
        AssertTangents(front!);
        AssertTangents(back!);
        using var simple = box.Simplify(0.9);
        AssertTangents(simple);
    }

    [TestMethod]
    public void Subtract_WithoutTangents_AddsNone()
    {
        using var box = CreateBox();
        using var tool = CreateBox();
        using var result = box.Subtract(tool, Matrix4x4.CreateTranslation(1, 0, 0));
        Assert.IsTrue(result.VertexProps.All(p => p.Tangent == VertexProperties.DefaultTangent));
    }

    [TestMethod]
    public void Subtract_OpenGeometry_Throws()
    {
        using var open = CreateBox();
        open.Indices.RemoveRange(0, 3);
        using var tool = CreateBox(1);
        Assert.ThrowsExactly<OpenMeshException>(() => open.Subtract(tool));
    }

    [TestMethod]
    public void Split_ReturnsSideOfNormalFirst()
    {
        using var box = CreateBox();
        // x = 0.5, with a normal that is not normalized
        var (front, back) = box.Split(new Plane(2, 0, 0, -1));
        Assert.IsNotNull(front);
        Assert.IsNotNull(back);
        Assert.AreEqual(2f, Volume(front), Tolerance);
        Assert.AreEqual(6f, Volume(back), Tolerance);
        Assert.AreEqual(0.5f, front.BoundingBoxLocal.Minimum.X, Tolerance);
        AssertRenderable(front);
        AssertRenderable(back);
    }

    [TestMethod]
    public void Split_PlaneBesideGeometry_ReturnsNull()
    {
        using var box = CreateBox();
        var (front, back) = box.Split(new Plane(1, 0, 0, -5));
        Assert.IsNull(front);
        Assert.IsNotNull(back);
        Assert.AreEqual(8f, Volume(back), Tolerance);
    }

    [TestMethod]
    public void Split_WithoutNormal_Throws()
    {
        using var box = CreateBox();
        Assert.ThrowsExactly<ArgumentException>(() => box.Split(default));
    }

    [TestMethod]
    [DataRow(MissingNormals.Flat)]
    [DataRow(MissingNormals.Smooth)]
    public void Repair_ClosesHole(MissingNormals normals)
    {
        using var open = CreateBox();
        open.Indices.RemoveRange(0, 3);
        using var repaired = open.Repair(missingNormals: normals);
        Assert.AreEqual(8f, Volume(repaired), Tolerance);
        Assert.AreEqual(normals == MissingNormals.Flat, repaired.HasFlatNormals);
        AssertRenderable(repaired);
    }

    [TestMethod]
    public void Simplify_ReducesTriangles()
    {
        using var ball = CreateSphere(1);
        using var result = ball.Simplify(0.5);
        Assert.IsLessThan(ball.Indices.Count * 0.6, result.Indices.Count);
        AssertRenderable(result);
    }

    [TestMethod]
    public void CopyTo_DynamicGeometryInManager_ReplacesContents()
    {
        using var context = new MockContext();
        context.Initialize();
        using var manager = new GeometryManager(context);
        using var target = new Geometry(isDynamic: true);
        using var box = CreateBox();
        using var mesh = box.ToCraterMesh();
        mesh.CopyTo(target);
        Assert.IsTrue(manager.Add(target).Valid);
        Assert.AreEqual(GeometryBufferType.None, target.BufferDirty);

        using var larger = CreateBox(6);
        using var largerMesh = larger.ToCraterMesh();
        largerMesh.CopyTo(target);

        Assert.AreEqual(GeometryBufferType.All, target.BufferDirty);
        Assert.AreEqual(new Vector3(3), target.BoundingBoxLocal.Maximum);
        Assert.AreEqual(ResultCode.Ok, target.UpdateBuffers(context));
    }

    [TestMethod]
    public void CopyTo_StaticGeometryInManager_ReplacesItsContents()
    {
        using var context = new MockContext();
        context.Initialize();
        using var manager = new GeometryManager(context);
        using var target = CreateBox();
        Assert.IsTrue(manager.Add(target).Valid);
        manager.UpdateDirtyBuffers(context);
        var version = manager.StaticIndexVersion;
        using var tool = CreateBox();
        for (var i = 0; i < tool.Vertices.Count; ++i)
        {
            tool.Vertices[i] += new Vector4(0.3f, 0.3f, 0.3f, 0);
        }
        using var result = target.Subtract(tool);
        using var mesh = result.ToCraterMesh();

        mesh.CopyTo(target);
        manager.UpdateDirtyBuffers(context);

        Assert.AreEqual(result.Vertices.Count, target.UploadedVertexCount);
        Assert.AreEqual((int)target.IndexCount, manager.TotalStaticIndexCount);
        Assert.IsGreaterThan(version, manager.StaticIndexVersion);
    }
}
