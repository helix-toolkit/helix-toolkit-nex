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
            Assert.AreEqual(1f, MathF.Abs(props.Tangent.W));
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

    private static readonly Vector2[] Octagon =
    [
        .. Enumerable
            .Range(0, 8)
            .Select(i => new Vector2(MathF.Cos(i * MathF.PI / 4), MathF.Sin(i * MathF.PI / 4))),
    ];

    private static readonly Vector3[] Path = [Vector3.Zero, new(0, 0, 2), new(1, 0, 4)];

    private static Vector3[,] CreateGrid()
    {
        var grid = new Vector3[4, 5];
        for (var i = 0; i < 4; ++i)
        {
            for (var j = 0; j < 5; ++j)
            {
                grid[i, j] = new Vector3(j, i, 0);
            }
        }
        return grid;
    }

    private static readonly Dictionary<string, (bool Closed, Action<MeshBuilder> Add)> Shapes = new()
    {
        ["Arrow"] = (true, b => b.AddArrow(Vector3.Zero, new Vector3(3, 0, 0), 0.2f)),
        ["Cone"] = (true, b => b.AddCone(Vector3.Zero, Vector3.UnitZ, 1, 0.5f, 2, true, true, 12)),
        ["Cube"] = (true, b => b.AddCube()),
        ["Dodecahedron"] = (
            true,
            b => b.AddDodecahedron(Vector3.Zero, Vector3.UnitX, Vector3.UnitZ, 1)
        ),
        ["Ellipsoid"] = (true, b => b.AddEllipsoid(Vector3.Zero, 1, 2, 5, 16, 12)),
        ["ExtrudedGeometry"] = (
            false,
            b => b.AddExtrudedGeometry(Octagon, Vector3.UnitX, Vector3.Zero, Vector3.UnitZ)
        ),
        ["ExtrudedSegments"] = (
            false,
            b =>
                b.AddExtrudedSegments(
                    [new(1, -1), new(1, 1), new(5, -1), new(5, 1)],
                    Vector3.UnitX,
                    Vector3.Zero,
                    Vector3.UnitZ
                )
        ),
        ["Octahedron"] = (
            true,
            b => b.AddOctahedron(Vector3.Zero, Vector3.UnitX, Vector3.UnitZ, 1, 2)
        ),
        ["Pipe"] = (true, b => b.AddPipe(Vector3.Zero, Vector3.UnitZ, 1, 2, 12)),
        ["Polygon2D"] = (
            false,
            b => b.AddPolygon(Octagon, Vector3.UnitX, Vector3.UnitY, Vector3.Zero)
        ),
        ["Polygon3D"] = (
            false,
            b => b.AddPolygon([.. Octagon.Select(p => new Vector3(p.X, p.Y, 0))])
        ),
        ["Pyramid"] = (true, b => b.AddPyramid(Vector3.Zero, 1, 1, true)),
        ["RectangularMesh"] = (false, b => b.AddRectangularMesh(CreateGrid())),
        ["RectangularMeshFlipped"] = (
            false,
            b => b.AddRectangularMesh([.. CreateGrid().Cast<Vector3>()], 5, true)
        ),
        ["SharedIcosahedron"] = (true, b => b.AddRegularIcosahedron(Vector3.Zero, 1, true)),
        ["Sphere"] = (true, b => b.AddSphere(Vector3.Zero, 1, 16, 12)),
        ["SubdivisionSphere"] = (true, b => b.AddSubdivisionSphere(Vector3.Zero, 1, 2)),
        ["SurfaceOfRevolution"] = (
            false,
            b =>
                b.AddSurfaceOfRevolution(
                    Vector3.Zero,
                    Vector3.UnitZ,
                    [new(1, 0), new(1, 1), new(0.5f, 2)],
                    [0, 1, 1, 2],
                    12,
                    [0, 0.5f, 1]
                )
        ),
        ["Tetrahedron"] = (
            true,
            b => b.AddTetrahedron(Vector3.Zero, Vector3.UnitX, Vector3.UnitZ, 1)
        ),
        ["Torus"] = (true, b => b.AddTorus(5, 1, 16, 12)),
        ["SelfIntersectingTorus"] = (true, b => b.AddTorus(1, 2, 16, 12)),
        ["Tube"] = (true, b => b.AddTube(Path, 1, 8, false, true, true)),
        ["ClosedTube"] = (
            true,
            b =>
                b.AddTube(
                    [Vector3.Zero, new(4, 0, 0), new(4, 4, 0), new(0, 4, 0)],
                    1,
                    8,
                    true
                )
        ),
    };

    public static IEnumerable<object[]> ShapeNames => Shapes.Keys.Select(name => new object[] { name });

    // A shape has to be the same whether or not the builder already contains something else
    [TestMethod]
    [DynamicData(nameof(ShapeNames))]
    public void Shape_IsValid(string name)
    {
        foreach (var addFirst in new[] { false, true })
        {
            var builder = new MeshBuilder(true, true, true);
            if (addFirst)
            {
                builder.AddBox(new Vector3(50), 1, 1, 1);
            }
            var firstVertex = (uint)builder.Positions.Count;
            var firstIndex = builder.TriangleIndices.Count;
            Shapes[name].Add(builder);

            AssertValid(builder.ToGeometry(), firstVertex, firstIndex, Shapes[name].Closed);
        }
    }

    private static void AssertValid(
        Geometry geometry,
        uint firstVertex = 0,
        int firstIndex = 0,
        bool closed = true
    )
    {
        Assert.IsNull(geometry.Validate());
        Assert.IsTrue(geometry.Indices.Count > firstIndex, "No triangles");
        var edges = new Dictionary<(Vector3, Vector3), int>();
        var volume = 0f;
        for (var t = firstIndex; t < geometry.Indices.Count; t += 3)
        {
            uint[] triangle =
            [
                geometry.Indices[t],
                geometry.Indices[t + 1],
                geometry.Indices[t + 2],
            ];
            Assert.IsTrue(triangle.All(i => i >= firstVertex), "Uses vertices of another shape");
            var p = triangle.Select(i => geometry.Vertices[(int)i].ToVector3()).ToArray();
            var cross = Vector3.Cross(p[1] - p[0], p[2] - p[0]);
            if (cross.Length() < 1e-5f)
            {
                continue; // E.g. at the tip of a cone
            }

            volume += Vector3.Dot(p[0], Vector3.Cross(p[1], p[2])) / 6;
            for (var i = 0; i < 3; ++i)
            {
                var props = geometry.VertexProps[(int)triangle[i]];
                var tangent = props.Tangent.ToVector3();
                Assert.AreEqual(1f, props.Normal.Length(), 2e-3f, "Normal length");
                Assert.IsTrue(Vector3.Dot(cross, props.Normal) > 0, "Normal against the triangle");
                Assert.AreEqual(1f, tangent.Length(), 1e-2f, "Tangent length");
                Assert.AreEqual(0f, Vector3.Dot(props.Normal, tangent), 2e-2f, "Tangent direction");

                var edge = (Round(p[i]), Round(p[(i + 1) % 3]));
                edges[edge] = edges.GetValueOrDefault(edge) + 1;
            }
        }

        if (closed)
        {
            Assert.IsTrue(volume > 0, "Inside out");
            foreach (var ((start, end), count) in edges)
            {
                Assert.AreEqual(count, edges.GetValueOrDefault((end, start)), "Open edge");
            }
        }
    }

    // Adding zero turns -0 into 0
    private static Vector3 Round(Vector3 p) =>
        new(MathF.Round(p.X, 3) + 0f, MathF.Round(p.Y, 3) + 0f, MathF.Round(p.Z, 3) + 0f);

    [TestMethod]
    public void ToGeometry_Tangents_ContainHandedness()
    {
        var geometry = CreateBox(tangents: true);

        for (var t = 0; t < geometry.Indices.Count; t += 3)
        {
            int i0 = (int)geometry.Indices[t],
                i1 = (int)geometry.Indices[t + 1],
                i2 = (int)geometry.Indices[t + 2];
            var props = geometry.VertexProps[i0];
            var uv1 = geometry.VertexProps[i1].TexCoord - props.TexCoord;
            var uv2 = geometry.VertexProps[i2].TexCoord - props.TexCoord;
            var e1 = (geometry.Vertices[i1] - geometry.Vertices[i0]).ToVector3();
            var e2 = (geometry.Vertices[i2] - geometry.Vertices[i0]).ToVector3();
            var vDirection = (e2 * uv1.X - e1 * uv2.X) / (uv1.X * uv2.Y - uv2.X * uv1.Y);
            var bitangent =
                Vector3.Cross(props.Normal, props.Tangent.ToVector3()) * props.Tangent.W;

            // Points to the top of the image, as glTF normal maps expect
            Assert.IsTrue(Vector3.Dot(bitangent, vDirection) < 0);
        }
    }

    [TestMethod]
    public void AddSubdivisionSphere_TextureDoesNotRunBackwards()
    {
        var builder = new MeshBuilder();
        builder.AddSubdivisionSphere(Vector3.Zero, 1, 2);
        var geometry = builder.ToGeometry();

        for (var t = 0; t < geometry.Indices.Count; t += 3)
        {
            var u = Enumerable
                .Range(t, 3)
                .Select(i => geometry.VertexProps[(int)geometry.Indices[i]].TexCoord.X)
                .ToArray();
            Assert.IsTrue(u.Max() - u.Min() <= 0.5f);
        }
    }

    [TestMethod]
    public void AddOctahedron_HasTwoTips()
    {
        var builder = new MeshBuilder();
        builder.AddOctahedron(Vector3.Zero, Vector3.UnitX, Vector3.UnitZ, 1, 2);
        var bounds = builder.ToGeometry().BoundingBoxLocal;

        Assert.AreEqual(new Vector3(-0.5f, -0.5f, -2), bounds.Minimum);
        Assert.AreEqual(new Vector3(0.5f, 0.5f, 2), bounds.Maximum);
    }

    [TestMethod]
    public void AddTorus_WithoutTorusDiameter_UsesTubeDiameter()
    {
        var builder = new MeshBuilder();
        builder.AddTorus(0, 2, 16, 16);

        Assert.AreEqual(1f, builder.ToGeometry().BoundingBoxLocal.Maximum.Z, 1e-5f);
    }

    [TestMethod]
    public void AddRectangularMesh_Closed0_ConnectsLastAndFirstRow()
    {
        var points = new Vector3[8, 2];
        for (var i = 0; i < 8; ++i)
        {
            points[i, 0] = new Vector3(Octagon[i].X, Octagon[i].Y, 0);
            points[i, 1] = new Vector3(Octagon[i].X, Octagon[i].Y, 1);
        }
        var builder = new MeshBuilder();
        builder.AddRectangularMesh(points, closed0: true);

        // Only the two rings at the ends are open
        Assert.AreEqual(2 * 8 * 2, builder.ToGeometry().FindBorderEdges().Count);
    }

    [TestMethod]
    public void AddQuads_AddsTwoTrianglesPerQuad()
    {
        var builder = new MeshBuilder(false, false);
        builder.AddQuads(new Vector3[8], null, null);

        CollectionAssert.AreEqual(
            new[] { 0, 1, 2, 2, 3, 0, 4, 5, 6, 6, 7, 4 },
            builder.TriangleIndices.ToArray()
        );
    }

    [TestMethod]
    [DataRow(1f, 2f, 5f)]
    [DataRow(-1f, 2f, 1f)]
    public void Scale_KeepsNormalsAndFrontFaces(float x, float y, float z)
    {
        var builder = new MeshBuilder(true, true, true);
        builder.AddSphere(Vector3.Zero, 1, 32, 32);
        builder.Scale(x, y, z);
        var geometry = builder.ToGeometry();

        AssertValid(geometry);
        for (var i = 0; i < geometry.Vertices.Count; ++i)
        {
            var p = geometry.Vertices[i].ToVector3();
            var expected = Vector3.Normalize(p / new Vector3(x * x, y * y, z * z));
            Assert.IsTrue(Vector3.Dot(expected, geometry.VertexProps[i].Normal) > 0.999f);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void SubdivideLinear_InterpolatesTextureCoordinates(bool barycentric)
    {
        var builder = new MeshBuilder(true, true, true);
        builder.AddQuad(Vector3.Zero, Vector3.UnitX, new Vector3(1, 1, 0), Vector3.UnitY);
        builder.ToGeometry();
        builder.SubdivideLinear(barycentric);
        var geometry = builder.ToGeometry();

        for (var i = 0; i < geometry.Vertices.Count; ++i)
        {
            var uv = geometry.VertexProps[i].TexCoord;
            Assert.AreEqual(geometry.Vertices[i].X, uv.X, 1e-5f);
            Assert.AreEqual(geometry.Vertices[i].Y, uv.Y, 1e-5f);
        }
    }

    [TestMethod]
    public void ChamferCorner_KeepsNormals()
    {
        var builder = new MeshBuilder();
        builder.AddBox(Vector3.Zero, 2, 2, 2);
        builder.ChamferCorner(Vector3.One, 0.2f);
        var geometry = builder.ToGeometry();

        Assert.IsNull(geometry.Validate());
        Assert.IsTrue(geometry.VertexProps.All(p => MathF.Abs(p.Normal.Length() - 1) < 2e-3f));
    }

    [TestMethod]
    public void Cut_PlaneNormalOfAnyLength()
    {
        var cut = CreateBox().Cut(new Vector3(0, 0, 0.5f), new Vector3(0, 0, 2));

        Assert.AreEqual(0.5f, cut.Indices.Min(i => cut.Vertices[(int)i].Z), 1e-5f);

        // 2z - 1 = 0
        var plane = new Plane(0, 0, 2, -1);
        cut = CreateBox().Cut(plane);
        Assert.AreEqual(0.5f, cut.Indices.Min(i => cut.Vertices[(int)i].Z), 1e-5f);
        var segments = CreateBox().GetContourSegments(plane);
        Assert.IsTrue(segments.Count > 0 && segments.All(p => MathF.Abs(p.Z - 0.5f) < 1e-5f));
    }

    [TestMethod]
    public void Append_SimplifiedGeometry_CalculatesNormals()
    {
        var builder = new MeshBuilder();
        builder.Append(CreateBox().Simplify(1e-6f));
        builder.Append(new MeshSimplification(CreateBox()).Simplify(10));

        AssertUnitNormals(builder.ToGeometry());
    }

    [TestMethod]
    [DataRow(1f)]
    [DataRow(0.001f)]
    public void AddPolygon_RepeatedAndCollinearPoints(float size)
    {
        var builder = new MeshBuilder(true, true, true);
        builder.AddPolygon(
            [Vector3.Zero, Vector3.Zero, new(size, 0, 0), new(size, size, 0), new(0, size, 0)]
        );
        builder.AddPolygon(
            [Vector3.Zero, new(size / 2, 0, 0), new(size, 0, 0), new(size, size, 0), new(0, size, 0)]
        );

        foreach (var props in builder.ToGeometry().VertexProps)
        {
            Assert.IsTrue(Vector3.Distance(Vector3.UnitZ, props.Normal) < 1e-5f);
            Assert.IsTrue(float.IsFinite(props.TexCoord.LengthSquared()));
            Assert.AreEqual(1f, props.Tangent.ToVector3().Length(), 1e-4f);
        }
    }

    [TestMethod]
    public void AddArrow_WithoutShaft_HasNoNaN()
    {
        var builder = new MeshBuilder(true, true, true);
        builder.AddArrow(Vector3.Zero, new Vector3(3, 0, 0), 1);

        Assert.IsTrue(
            builder
                .ToGeometry()
                .VertexProps.All(p =>
                    float.IsFinite(p.Normal.LengthSquared())
                    && float.IsFinite(p.Tangent.LengthSquared())
                )
        );
    }

    [TestMethod]
    [DataRow(0f)]
    [DataRow(1f)]
    [DataRow(1e11f)]
    public void AddSphere_AnyRadius_HasUnitNormals(float radius)
    {
        var builder = new MeshBuilder();
        builder.AddSphere(Vector3.Zero, radius, 8, 8);

        AssertUnitNormals(builder.ToGeometry());
    }

    [TestMethod]
    public void AddTorus_SelfIntersecting_NeedsThreeDivisions()
    {
        var builder = new MeshBuilder();
        Assert.ThrowsExactly<InvalidOperationException>(() => builder.AddTorus(1, 2, 16, 2));
        builder.AddTorus(1, 2, 16, 3);
        Assert.IsNull(builder.ToGeometry().Validate());
    }

    [TestMethod]
    public void ComputeTangents_SmallTextureCoordinates()
    {
        var builder = new MeshBuilder(true, true, true);
        builder.AddPolygon(
            [.. Enumerable.Range(0, 64).Select(i => 0.001f * Direction(i * MathF.PI / 32))],
            Vector3.UnitX,
            Vector3.UnitY,
            Vector3.Zero
        );

        foreach (var props in builder.ToGeometry().VertexProps)
        {
            Assert.IsTrue(Vector3.Distance(Vector3.UnitX, props.Tangent.ToVector3()) < 1e-2f);
        }

        static Vector2 Direction(float angle) => new(MathF.Cos(angle), MathF.Sin(angle));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void CalculatedTangents_AreUpdatedAfterChanges(bool subdivide)
    {
        var builder = new MeshBuilder();
        builder.AddSphere(Vector3.Zero, 1, 16, 16);
        builder.ComputeNormalsAndTangents(MeshFaces.Default, true);
        if (subdivide)
        {
            builder.SubdivideLinear();
        }
        else
        {
            builder.Scale(1, 2, 5);
        }

        foreach (var props in builder.ToGeometry().VertexProps)
        {
            var tangent = props.Tangent.ToVector3();
            Assert.AreEqual(1f, tangent.Length(), 1e-3f);
            Assert.AreEqual(0f, Vector3.Dot(props.Normal, tangent), 1e-3f);
        }
    }

    private static void AssertUnitNormals(Geometry geometry)
    {
        foreach (var props in geometry.VertexProps)
        {
            Assert.AreEqual(1f, props.Normal.Length(), 2e-3f);
        }
    }

    [TestMethod]
    public void Cut_PlaneThroughVertices_LeavesNoHoles()
    {
        var builder = new MeshBuilder(false, false);
        builder.AddBox(Vector3.Zero, 2, 2, 2);
        builder.SubdivideLinear();
        var box = builder.ToGeometry();

        var cut = box.Cut(Vector3.Zero, Vector3.UnitZ);
        var area = 0f;
        for (var t = 0; t < cut.Indices.Count; t += 3)
        {
            var p0 = cut.Vertices[(int)cut.Indices[t]].ToVector3();
            var p1 = cut.Vertices[(int)cut.Indices[t + 1]].ToVector3();
            var p2 = cut.Vertices[(int)cut.Indices[t + 2]].ToVector3();
            area += Vector3.Cross(p1 - p0, p2 - p0).Length() / 2;
        }
        var segments = box.GetContourSegments(Vector3.Zero, Vector3.UnitZ);
        var length = 0f;
        for (var i = 0; i < segments.Count; i += 2)
        {
            length += Vector3.Distance(segments[i], segments[i + 1]);
        }

        Assert.AreEqual(4f + 4 * 2, area, 1e-4f, "One face and four half faces");
        Assert.AreEqual(8f, length, 1e-4f, "The contour is complete");
    }

    [TestMethod]
    public void Simplify_ChainOfClosePositions()
    {
        var geometry = new Geometry(
            [new(0, 0, 0, 1), new(0.09f, 0, 0, 1), new(0.18f, 0, 0, 1)],
            [0u, 1u, 2u]
        );

        var result = geometry.Simplify(0.01f);

        Assert.AreEqual(2, result.Vertices.Count);
        Assert.IsNull(result.Validate());
    }

    [TestMethod]
    public void CalculateNormals_IgnoresDegenerateTriangles()
    {
        // The last vertex is not used, the second triangle is a line
        var geometry = new Geometry(
            [new(0, 0, 0, 1), new(1, 0, 0, 1), new(0, 1, 0, 1), new(2, 0, 0, 1), new(5, 5, 5, 1)],
            Enumerable.Repeat(VertexProperties.Empty, 5),
            [0u, 1u, 2u, 0u, 1u, 3u]
        );

        var normals = geometry.CalculateNormals();
        geometry.UpdateNormals();

        for (var i = 0; i < 5; ++i)
        {
            var expected = i < 3 ? Vector3.UnitZ : Vector3.Zero;
            Assert.IsTrue(Vector3.Distance(expected, normals[i]) < 2e-3f);
            Assert.IsTrue(Vector3.Distance(expected, geometry.VertexProps[i].Normal) < 2e-3f);
        }
    }

    [TestMethod]
    public void FindSharpEdges_WorksForSmallMeshes()
    {
        var builder = new MeshBuilder();
        builder.AddBox(Vector3.Zero, 0.01f, 0.01f, 0.01f);

        Assert.AreEqual(12 * 2, builder.ToGeometry().FindSharpEdges(20).Count);
    }

    [TestMethod]
    public void GeometryCopy_KeepsVertexColors()
    {
        var geometry = CreateBox();
        geometry.VertexColors.AddRange(Enumerable.Repeat(Vector4.One, geometry.Vertices.Count));

        CollectionAssert.AreEqual(
            geometry.VertexColors.ToArray(),
            new Geometry(geometry).VertexColors.ToArray()
        );
    }
}
