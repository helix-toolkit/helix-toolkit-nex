using System.Numerics;
using HelixToolkit.Nex.Maths;

namespace HelixToolkit.Nex.Geometries.Tests;

[TestClass]
public sealed class MeshBuilderTests
{
    private static Geometry CreateBox(bool tangents = false)
    {
        var builder = new MeshBuilder(true, true, tangents);
        builder.AddBox(Vector3.Zero, 2, 2, 2);
        return builder.ToGeometry();
    }

    [TestMethod]
    public void ToGeometry_Box_HasAllAttributesAndBounds()
    {
        var geometry = CreateBox(tangents: true);

        Assert.AreEqual(24, geometry.Vertices.Count);
        Assert.AreEqual(24, geometry.VertexProps.Count);
        Assert.AreEqual(36, geometry.Indices.Count);
        Assert.IsNull(geometry.Validate());
        Assert.IsFalse(geometry.IsBoundDirty);
        Assert.AreEqual(new Vector3(-1), geometry.BoundingBoxLocal.Minimum);
        Assert.AreEqual(new Vector3(1), geometry.BoundingBoxLocal.Maximum);
        foreach (var props in geometry.VertexProps)
        {
            var tangent = props.Tangent.ToVector3();
            Assert.AreEqual(1f, props.Normal.Length(), 1e-5f);
            Assert.AreEqual(1f, tangent.Length(), 1e-5f);
            Assert.AreEqual(0f, Vector3.Dot(props.Normal, tangent), 1e-5f);
            Assert.AreEqual(1f, props.Tangent.W);
        }
    }

    [TestMethod]
    public void ToGeometry_WithoutOptionalAttributes_UsesEmptyProperties()
    {
        var builder = new MeshBuilder(false, false);
        builder.AddSubdivisionSphere(Vector3.Zero, 1, 1);

        var geometry = builder.ToGeometry();

        Assert.AreEqual(geometry.Vertices.Count, geometry.VertexProps.Count);
        Assert.AreEqual(Vector3.Zero, geometry.VertexProps[0].Normal);
        Assert.AreEqual(VertexProperties.DefaultTangent, geometry.VertexProps[0].Tangent);
    }

    [TestMethod]
    public void ToGeometry_NoTriangles_ReturnsEmptyGeometry()
    {
        var geometry = new MeshBuilder().ToGeometry();

        Assert.AreEqual(0, geometry.Vertices.Count);
        Assert.AreEqual(0, geometry.Indices.Count);
    }

    [TestMethod]
    public void ToGeometry_CopiesTheData()
    {
        var builder = new MeshBuilder(true, true, true);
        builder.AddBox(Vector3.Zero, 2, 2, 2);
        var first = builder.ToGeometry();

        builder.AddBox(Vector3.One, 2, 2, 2);
        var second = builder.ToGeometry();

        Assert.AreEqual(24, first.Vertices.Count);
        Assert.AreEqual(36, first.Indices.Count);
        Assert.AreEqual(48, second.Vertices.Count);
        Assert.AreNotEqual(Vector3.Zero, second.VertexProps[47].Tangent.ToVector3());
    }

    [TestMethod]
    public void Append_Geometry_OffsetsIndices()
    {
        var builder = new MeshBuilder();
        builder.AddBox(Vector3.Zero, 2, 2, 2);
        var box = CreateBox();

        builder.Append(box);
        var geometry = builder.ToGeometry();

        Assert.AreEqual(48, geometry.Vertices.Count);
        Assert.AreEqual(box.Indices[0] + 24, geometry.Indices[36]);
        Assert.AreEqual(box.VertexProps[5].Normal, geometry.VertexProps[29].Normal);
        Assert.AreEqual(box.VertexProps[5].TexCoord, geometry.VertexProps[29].TexCoord);
    }

    [TestMethod]
    public void Cut_KeepsOnlyTheSideBelowThePlaneNormal()
    {
        var box = CreateBox();

        var cut = box.Cut(Vector3.Zero, Vector3.UnitZ);

        Assert.IsNull(cut.Validate());
        Assert.IsTrue(cut.Indices.Count > 0);
        Assert.AreEqual(36, box.Indices.Count, "The source is unchanged.");
        var sides = cut.Indices.ToArray().Select(i => cut.Vertices[(int)i].Z).ToArray();
        Assert.IsTrue(sides.All(z => z >= -1e-5f) || sides.All(z => z <= 1e-5f));
    }

    [TestMethod]
    public void NoSharedVertices_KeepsAllVertexAttributes()
    {
        var box = CreateBox(tangents: true);
        var target = new MorphTarget("Lift");
        for (var i = 0; i < box.Vertices.Count; ++i)
        {
            box.VertexColors.Add(new Vector4(i));
            target.PositionDeltas.Add(new Vector3(i));
        }
        box.MorphTargets.Add(target);

        var result = box.NoSharedVertices();

        Assert.AreEqual(36, result.Vertices.Count);
        for (var i = 0; i < 36; ++i)
        {
            var source = (int)box.Indices[i];
            Assert.AreEqual((uint)i, result.Indices[i]);
            Assert.AreEqual(box.Vertices[source], result.Vertices[i]);
            Assert.AreEqual(box.VertexProps[source].Tangent, result.VertexProps[i].Tangent);
            Assert.AreEqual(new Vector4(source), result.VertexColors[i]);
            Assert.AreEqual(new Vector3(source), result.MorphTargets[0].PositionDeltas[i]);
        }
        Assert.AreEqual(0, result.MorphTargets[0].NormalDeltas.Count);
    }

    [TestMethod]
    public void RemoveIsolatedVertices_RemapsIndices()
    {
        var geometry = new Geometry();
        for (var i = 0f; i < 5; ++i)
        {
            geometry.Vertices.Add(new Vector4(i, i * i, 0, 1));
        }
        geometry.Indices.AddRange([1u, 3u, 4u]);

        var result = geometry.RemoveIsolatedVertices();

        CollectionAssert.AreEqual(new uint[] { 0, 1, 2 }, result.Indices.ToArray());
        CollectionAssert.AreEqual(
            new[] { 1f, 3f, 4f },
            result.Vertices.ToArray().Select(v => v.X).ToArray()
        );
        Assert.AreEqual(0, result.VertexProps.Count);
    }

    [TestMethod]
    public void MeshSimplification_ReducesTriangles()
    {
        var builder = new MeshBuilder();
        builder.AddSphere(Vector3.Zero, 1, 16, 16);
        var sphere = builder.ToGeometry();

        var result = new MeshSimplification(sphere).Simplify(100);

        Assert.IsNull(result.Validate());
        Assert.IsTrue(result.Indices.Count > 0 && result.Indices.Count < sphere.Indices.Count);
        Assert.AreEqual(result.Vertices.Count, result.VertexProps.Count);
    }

    [TestMethod]
    public void Validate_ReportsBadIndices()
    {
        var geometry = new Geometry();
        geometry.Vertices.Add(new Vector4(0, 0, 0, 1));
        geometry.Indices.AddRange([0u, 0u, 7u]);

        StringAssert.Contains(geometry.Validate(), "Wrong index 7");
    }
}
