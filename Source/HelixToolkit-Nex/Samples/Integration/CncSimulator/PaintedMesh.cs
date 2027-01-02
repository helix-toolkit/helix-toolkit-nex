using System.Numerics;
using Crater;
using HelixToolkit.Nex;
using HelixToolkit.Nex.Geometries;
using HelixToolkit.Nex.Graphics;
using HelixToolkit.Nex.Maths;

namespace CncSimulator;

/// <summary>
/// The vertices of a mesh with the normals and colors that are needed to draw it.
/// </summary>
/// <remarks>
/// The meshes that are cut have only positions. Borders between normals or colors would keep Crater from removing
/// triangles in <see cref="SolidCutter"/>. All the work is done in <see cref="Create"/>, which can run in the
/// background, so that <see cref="Show"/> takes hardly any time of a frame.
/// </remarks>
internal sealed class PaintedMesh
{
    /// <summary>Edges that are sharper than this stay visible. Smaller ones come from the tessellation.</summary>
    private static readonly float _creaseCosine = MathF.Cos(float.DegreesToRadians(30f));

    private readonly FastList<Vector4> _vertices;
    private readonly FastList<VertexProperties> _properties;
    private readonly FastList<Vector4> _colors;
    private readonly FastList<uint> _indices;

    private PaintedMesh(int count)
    {
        _vertices = CreateList<Vector4>(count);
        _properties = CreateList<VertexProperties>(count);
        _colors = CreateList<Vector4>(count);
        _indices = CreateList<uint>(count);
    }

    public bool IsEmpty => _vertices.Count == 0;

    /// <param name="mesh">The mesh to copy. It can be empty.</param>
    /// <param name="getColor">Gets the color of a triangle from its corners.</param>
    public static PaintedMesh Create(Mesh mesh, Func<Vector3, Vector3, Vector3, Vector4> getColor)
    {
        if (mesh.TriangleCount == 0)
        {
            return new PaintedMesh(0);
        }
        var points = mesh.Positions.Span;
        var indices = mesh.Indices.Span;
        var result = new PaintedMesh(indices.Length);
        var vertices = result._vertices.GetInternalArray();
        var colors = result._colors.GetInternalArray();

        // The length of each face normal is twice the area, so that large faces count more
        var faceNormals = new Vector3[indices.Length / 3];
        // The corners at the same position are a linked list
        var firstCorners = new Dictionary<Vector3, int>(points.Length);
        var nextCorners = new int[indices.Length];
        for (var i = 0; i < indices.Length; i += 3)
        {
            var a = points[(int)indices[i]];
            var b = points[(int)indices[i + 1]];
            var c = points[(int)indices[i + 2]];
            faceNormals[i / 3] = Vector3.Cross(b - a, c - a);
            colors.AsSpan(i, 3).Fill(getColor(a, b, c));
            AddCorner(i, a);
            AddCorner(i + 1, b);
            AddCorner(i + 2, c);
        }
        GC.KeepAlive(mesh); // The spans point into its memory

        var properties = result._properties.GetInternalArray();
        var corners = result._indices.GetInternalArray();
        for (var i = 0; i < nextCorners.Length; ++i)
        {
            var own = faceNormals[i / 3];
            var sum = Vector3.Zero;
            for (var k = firstCorners[vertices[i].ToVector3()]; k >= 0; k = nextCorners[k])
            {
                var other = faceNormals[k / 3];
                if (Vector3.Dot(own, other) >= _creaseCosine * own.Length() * other.Length())
                {
                    sum += other;
                }
            }
            // A triangle without an area has no normal, and nobody can see it
            var normal = sum.LengthSquared() > 1e-20f ? Vector3.Normalize(sum) : Vector3.UnitZ;
            properties[i] = new VertexProperties(normal, Vector2.Zero, VertexProperties.DefaultTangent);
            corners[i] = (uint)i;
        }
        return result;

        void AddCorner(int corner, Vector3 position)
        {
            vertices[corner] = new Vector4(position, 1f);
            nextCorners[corner] = firstCorners.TryGetValue(position, out var first) ? first : -1;
            firstCorners[position] = corner;
        }
    }

    /// <summary>
    /// Replaces the contents of a geometry. Call it on the thread that renders, and only once, because the geometry
    /// takes over the vertices.
    /// </summary>
    public void Show(Geometry geometry)
    {
        geometry.Vertices = _vertices;
        geometry.VertexProps = _properties;
        geometry.VertexColors = _colors;
        geometry.Indices = _indices;
        geometry.MarkDirty(GeometryBufferType.All);
        geometry.UpdateBounds();
    }

    private static FastList<T> CreateList<T>(int count)
    {
        var list = new FastList<T>(count);
        list.Resize(count);
        return list;
    }
}
