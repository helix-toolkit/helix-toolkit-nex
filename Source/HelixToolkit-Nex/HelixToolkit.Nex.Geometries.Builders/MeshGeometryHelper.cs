using System.Diagnostics;
using System.Text;
#if NET6_0_OR_GREATER
using System.Runtime.Intrinsics.X86;
using System.Runtime.Intrinsics;
#endif
namespace HelixToolkit.Nex.Geometries;

/// <summary>
/// Provides helper methods for mesh geometries.
/// </summary>
public static class MeshGeometryHelper
{
    /// <summary>
    /// Calculates the Normal vectors.
    /// </summary>
    /// <param name="mesh">
    /// The mesh.
    /// </param>
    /// <returns>
    /// Collection of Normal vectors.
    /// </returns>
    public static IList<Vector3> CalculateNormals(this Geometry mesh)
    {
        return CalculateNormals(mesh.GetPositions(), mesh.GetTriangleIndices());
    }

    /// <summary>
    /// Calculates the Normal vectors.
    /// </summary>
    /// <param name="positions">
    /// The positions.
    /// </param>
    /// <param name="triangleIndices">
    /// The triangle indices.
    /// </param>
    /// <returns>
    /// Collection of Normal vectors.
    /// </returns>
    public static IList<Vector3> CalculateNormals(
        IList<Vector3> positions,
        IList<int> triangleIndices
    )
    {
        var normals = new Vector3Collection(positions.Count);
        normals.Resize(positions.Count, true);
        for (var i = 0; i < triangleIndices.Count; i += 3)
        {
            var index0 = triangleIndices[i];
            var index1 = triangleIndices[i + 1];
            var index2 = triangleIndices[i + 2];
            var p0 = positions[index0];
            var p1 = positions[index1];
            var p2 = positions[index2];
            var u = p1 - p0;
            var v = p2 - p0;
            var w = Vector3.Cross(u, v);
            w = Vector3.Normalize(w);
            normals[index0] += w;
            normals[index1] += w;
            normals[index2] += w;
        }

        NormalizeInPlace(normals);
        return normals;
    }

    public static unsafe void NormalizeInPlace(Vector3Collection data)
    {
#pragma warning disable CS0219
        var elementCount = 3;
#pragma warning restore CS0219
        var currIndex = 0;
#if NET6_0_OR_GREATER
        if (MathSettings.EnableSIMD)
        {
            if (Sse2.IsSupported)
            {
                // Ref: https://virtuallyrandom.com/part-2-vector3-batch-normalization-fpu-vs-simd/
                Debug.Assert(Vector128<float>.Count == 4);
                var inc = Vector128<int>.Count * elementCount;
                var arrayCount = (data.Count - currIndex) * elementCount;
                int length = arrayCount - arrayCount % inc;
                fixed (void* dataPtr = data.GetInternalArray())
                {
                    float* floatData = (float*)dataPtr;
                    floatData += currIndex * elementCount;
                    for (int i = 0; i < length; i += inc, floatData += inc)
                    {
                        var vx = Sse.LoadVector128(floatData);
                        var vy = Sse.LoadVector128(floatData + 4);
                        var vz = Sse.LoadVector128(floatData + 8);
                        // Compute the reciprocal of magnitude: 1 / sqrt(x^2 + y^2 + z^2)
                        var sqX = Sse.Multiply(vx, vx);
                        var sqY = Sse.Multiply(vy, vy);
                        var sqZ = Sse.Multiply(vz, vz);
                        // first transpose
                        //
                        // 0: x0 y0 z0 x1    x0 y0 y1 z1
                        // 1: y1 z1 x2 y2 => z0 x1 x2 y2
                        // 2: z2 x3 y3 z3    z2 x3 y3 z3
                        var xpose1_0 = Sse.MoveLowToHigh(sqX, sqY);
                        var xpose1_1 = Sse.MoveHighToLow(sqY, sqX);
                        // second transpose
                        //
                        // 0: x0 y0 y1 z1    x0 y0 y1 z1
                        // 1: z0 x1 x2 y2 => z0 x1 z2 x3
                        // 2: z2 x3 y3 z3    x2 y2 y3 z3
                        var xpose2_1 = Sse.MoveLowToHigh(xpose1_1, sqZ);
                        var xpose2_2 = Sse.MoveHighToLow(sqZ, xpose1_1);
                        // third transpose
                        // 0: x0 y0 y1 z1    x0 y1 x2 y3
                        // 1: z0 x1 z2 x3 => z0 x1 z2 x3
                        // 2: x2 y2 y3 z3    y0 z1 y2 z3
                        var xpose3_0 = Sse.Shuffle(xpose1_0, xpose2_2, 0b10001000);
                        var xpose3_2 = Sse.Shuffle(xpose1_0, xpose2_2, 0b11011101);

                        var v = Sse.ReciprocalSqrt(Sse.Add(xpose3_2, Sse.Add(xpose3_0, xpose2_1)));

                        // Normalize with reciprocal of magnitude

                        // to apply it, we have to mangle it around again
                        //               s0, s0, s0, s1
                        // x, y, z, w => s1, s1, s2, s2
                        //               s2, s3, s3, s3
                        var scaleX = Sse.Shuffle(v, v, 0b01_00_00_00);
                        var scaleY = Sse.Shuffle(v, v, 0b10_10_01_01);
                        var scaleZ = Sse.Shuffle(v, v, 0b11_11_11_10);

                        vx = Sse.Multiply(vx, scaleX);
                        vy = Sse.Multiply(vy, scaleY);
                        vz = Sse.Multiply(vz, scaleZ);
                        Sse.Store(floatData, vx);
                        Sse.Store(floatData + 4, vy);
                        Sse.Store(floatData + 8, vz);
                    }
                }
                currIndex = length / elementCount;
            }
        }
#endif
        for (var i = currIndex; i < data.Count; i++)
        {
            data[i] = Vector3.Normalize(data[i]);
        }
    }

    /// <summary>
    /// Finds edges that are only connected to one triangle.
    /// </summary>
    /// <param name="mesh">
    /// A mesh geometry.
    /// </param>
    /// <returns>
    /// The edge indices for the edges that are only used by one triangle.
    /// </returns>
    public static IList<int> FindBorderEdges(this Geometry mesh)
    {
        var triangleIndices = mesh.GetTriangleIndices();
        var dict = new Dictionary<ulong, int>();

        for (var i = 0; i < triangleIndices.Count / 3; i++)
        {
            var i0 = i * 3;
            for (var j = 0; j < 3; j++)
            {
                var index0 = triangleIndices[i0 + j];
                var index1 = triangleIndices[i0 + ((j + 1) % 3)];
                var minIndex = Math.Min(index0, index1);
                var maxIndex = Math.Max(index1, index0);
                var key = CreateKey((uint)minIndex, (uint)maxIndex);
                if (dict.ContainsKey(key))
                {
                    dict[key] = dict[key] + 1;
                }
                else
                {
                    dict.Add(key, 1);
                }
            }
        }

        var edges = new IntCollection();
        foreach (var kvp in dict)
        {
            // find edges only used by 1 triangle
            if (kvp.Value == 1)
            {
                ReverseKey(kvp.Key, out uint i0, out uint i1);
                edges.Add((int)i0);
                edges.Add((int)i1);
            }
        }

        return edges;
    }

    /// <summary>
    /// Finds all edges in the mesh (each edge is only included once).
    /// </summary>
    /// <param name="mesh">
    /// A mesh geometry.
    /// </param>
    /// <returns>
    /// The edge indices (minimum index first).
    /// </returns>
    public static IList<int> FindEdges(this Geometry mesh)
    {
        var triangleIndices = mesh.GetTriangleIndices();
        var edges = new IntCollection();
        var dict = new HashSet<ulong>();

        for (var i = 0; i < triangleIndices.Count / 3; i++)
        {
            var i0 = i * 3;
            for (var j = 0; j < 3; j++)
            {
                var index0 = triangleIndices[i0 + j];
                var index1 = triangleIndices[i0 + ((j + 1) % 3)];
                var minIndex = Math.Min(index0, index1);
                var maxIndex = Math.Max(index1, index0);
                var key = CreateKey((uint)minIndex, (uint)maxIndex);
                if (!dict.Contains(key))
                {
                    edges.Add(minIndex);
                    edges.Add(maxIndex);
                    dict.Add(key);
                }
            }
        }

        return edges;
    }

#pragma warning disable IDE0052
    private readonly struct EdgeKey
    {
        private readonly Vector3 position0;
        private readonly Vector3 position1;

        public EdgeKey(Vector3 position0, Vector3 position1)
        {
            this.position0 = position0;
            this.position1 = position1;
        }
    }
#pragma warning restore IDE0052

    /// <summary>
    /// Finds all edges where the angle between adjacent triangle Normal vectors.
    /// is larger than minimumAngle
    /// </summary>
    /// <param name="mesh">
    /// A mesh geometry.
    /// </param>
    /// <param name="minimumAngle">
    /// The minimum angle between the Normal vectors of two adjacent triangles (degrees).
    /// </param>
    /// <returns>
    /// The edge indices.
    /// </returns>
    public static IList<int> FindSharpEdges(this Geometry mesh, float minimumAngle)
    {
        var positions = mesh.GetPositions();
        var triangleIndices = mesh.GetTriangleIndices();
        var edgeIndices = new IntCollection();
        var edgeNormals = new Dictionary<EdgeKey, Vector3>();
        for (var i = 0; i < triangleIndices.Count / 3; i++)
        {
            var i0 = i * 3;
            var p0 = positions[triangleIndices[i0]];
            var p1 = positions[triangleIndices[i0 + 1]];
            var p2 = positions[triangleIndices[i0 + 2]];
            var triangleNormal = Vector3.Cross(p1 - p0, p2 - p0);

            // Handle degenerated triangles.
            if (triangleNormal.LengthSquared() < 0.001f)
                continue;

            triangleNormal = Vector3.Normalize(triangleNormal);
            for (var j = 0; j < 3; j++)
            {
                var index0 = triangleIndices[i0 + j];
                var index1 = triangleIndices[i0 + (j + 1) % 3];
                var position0 = positions[index0];
                var position1 = positions[index1];
                var edgeKey = new EdgeKey(position0, position1);
                var reverseEdgeKey = new EdgeKey(position1, position0);
                if (
                    edgeNormals.TryGetValue(edgeKey, out var value)
                    || edgeNormals.TryGetValue(reverseEdgeKey, out value)
                )
                {
                    var rawDot = Vector3.Dot(triangleNormal, value);

                    // Acos returns NaN if rawDot > 1 or rawDot < -1
                    var dot = Math.Max(-1, Math.Min(rawDot, 1));

                    var angle = 180 / Math.PI * Math.Acos(dot);
                    if (angle > minimumAngle)
                    {
                        edgeIndices.Add(index0);
                        edgeIndices.Add(index1);
                    }
                }
                else
                {
                    edgeNormals.Add(edgeKey, triangleNormal);
                }
            }
        }
        return edgeIndices;
    }

    /// <summary>
    /// Creates a new mesh where no vertices are shared.
    /// </summary>
    /// <param name="input">
    /// The input mesh.
    /// </param>
    /// <returns>
    /// A new mesh.
    /// </returns>
    public static Geometry NoSharedVertices(this Geometry input)
    {
        var sourceVertices = input.GetTriangleIndices();
        var indices = new FastList<uint>(sourceVertices.Count);
        for (var i = 0; i < sourceVertices.Count; i++)
        {
            indices.Add((uint)i);
        }

        return SelectVertices(input, sourceVertices, indices);
    }

    /// <summary>
    /// Simplifies the specified mesh.
    /// </summary>
    /// <param name="mesh">
    /// The mesh.
    /// </param>
    /// <param name="eps">
    /// The tolerance.
    /// </param>
    /// <returns>
    /// A simplified mesh with positions only. Its normals have to be calculated again.
    /// </returns>
    public static Geometry Simplify(this Geometry mesh, float eps)
    {
        var positions = mesh.GetPositions();
        // Find common positions
        var dict = new Dictionary<int, int>(); // map position index to first occurence of same position
        for (var i = 0; i < positions.Count; i++)
        {
            for (var j = i + 1; j < positions.Count; j++)
            {
                if (dict.ContainsKey(j))
                {
                    continue;
                }
                var v = positions[i] - positions[j];
                var l2 = v.LengthSquared();
                if (l2 < eps)
                {
                    dict.Add(j, i);
                }
            }
        }

        var p = new FastList<Vector4>();
        var ti = new FastList<uint>(mesh.Indices.Count);

        // create new positions array
        var newIndex = new Dictionary<int, int>(); // map old index to new index
        for (var i = 0; i < positions.Count; i++)
        {
            if (!dict.ContainsKey(i))
            {
                newIndex.Add(i, p.Count);
                p.Add(positions[i].ToVector4(1));
            }
        }

        // Update triangle indices
        foreach (var index in mesh.GetTriangleIndices())
        {
            ti.Add((uint)(dict.TryGetValue(index, out var j) ? newIndex[j] : newIndex[index]));
        }

        return CreateFromPositions(p, ti);
    }

    /// <summary>
    /// Validates the specified mesh.
    /// </summary>
    /// <param name="mesh">The mesh.</param>
    /// <returns>Validation report or null if no issues were found.</returns>
    public static string? Validate(this Geometry mesh)
    {
        var sb = new StringBuilder();
        if (mesh.VertexProps.Count != 0 && mesh.VertexProps.Count != mesh.Vertices.Count)
        {
            sb.AppendLine("Wrong number of vertex properties");
        }

        if (mesh.VertexColors.Count != 0 && mesh.VertexColors.Count != mesh.Vertices.Count)
        {
            sb.AppendLine("Wrong number of vertex colors");
        }

        if (mesh.Indices.Count % 3 != 0)
        {
            sb.AppendLine("Triangle indices not complete");
        }

        for (var i = 0; i < mesh.Indices.Count; i++)
        {
            var index = mesh.Indices[i];
            if (index >= mesh.Vertices.Count)
            {
                sb.AppendFormat("Wrong index {0} in triangle {1} vertex {2}", index, i / 3, i % 3);
                sb.AppendLine();
            }
        }

        return sb.Length > 0 ? sb.ToString() : null;
    }

    /// <summary>
    /// Cuts the mesh with the specified plane.
    /// </summary>
    /// <param name="mesh">The mesh.</param>
    /// <param name="plane">The plane</param>
    /// <returns>
    /// The new geometry cut by the plane, with positions, normals and texture coordinates.
    /// </returns>
    public static Geometry Cut(this Geometry mesh, Plane plane)
    {
        return Cut(mesh, plane.GetPlanOrigin(), plane.Normal);
    }

    /// <summary>
    /// Cuts the mesh with the specified plane.
    /// </summary>
    /// <param name="mesh">
    /// The mesh.
    /// </param>
    /// <param name="planeOrigin">
    /// The plane origin.
    /// </param>
    /// <param name="planeNormal">
    /// The plane Normal.
    /// </param>
    /// <returns>
    /// The new geometry cut by the plane, with positions, normals and texture coordinates.
    /// </returns>
    public static Geometry Cut(
        this Geometry mesh,
        Vector3 planeOrigin,
        Vector3 planeNormal
    )
    {
        var hasProps = mesh.VertexProps.Count > 0;
        var meshBuilder = new MeshBuilder(hasProps, hasProps);
        var contourHelper = new ContourHelper(planeOrigin, planeNormal, mesh);
        meshBuilder.Positions = mesh.GetPositions();
        if (hasProps)
        {
            meshBuilder.Normals = mesh.GetNormals();
            meshBuilder.TextureCoordinates = mesh.GetTextureCoordinates();
        }

        var sourceIndices = mesh.GetTriangleIndices();
        for (var i = 0; i < sourceIndices.Count; i += 3)
        {
            var index0 = sourceIndices[i];
            var index1 = sourceIndices[i + 1];
            var index2 = sourceIndices[i + 2];

            contourHelper.ContourFacet(
                index0,
                index1,
                index2,
                out Vector3[] positions,
                out Vector3[] normals,
                out Vector2[] textureCoordinates,
                out int[] triangleIndices
            );

            foreach (var p in positions)
            {
                meshBuilder.Positions.Add(p);
            }

            if (meshBuilder.TextureCoordinates is not null)
            {
                foreach (var tc in textureCoordinates)
                {
                    meshBuilder.TextureCoordinates.Add(tc);
                }
            }

            if (meshBuilder.Normals is not null)
            {
                foreach (var n in normals)
                {
                    meshBuilder.Normals.Add(n);
                }
            }

            foreach (var ti in triangleIndices)
            {
                meshBuilder.TriangleIndices.Add(ti);
            }
        }

        return meshBuilder.ToGeometry();
    }

    /// <summary>
    /// Gets the contour segments.
    /// </summary>
    /// <param name="mesh">The mesh.</param>
    /// <param name="plane">The plane.</param>
    /// <returns></returns>
    public static IList<Vector3> GetContourSegments(this Geometry mesh, Plane plane)
    {
        return GetContourSegments(mesh, plane.GetPlanOrigin(), plane.Normal);
    }

    /// <summary>
    /// Gets the contour segments.
    /// </summary>
    /// <param name="mesh">
    /// The mesh.
    /// </param>
    /// <param name="planeOrigin">
    /// The plane origin.
    /// </param>
    /// <param name="planeNormal">
    /// The plane Normal.
    /// </param>
    /// <returns>
    /// The segments of the contour.
    /// </returns>
    public static IList<Vector3> GetContourSegments(
        this Geometry mesh,
        Vector3 planeOrigin,
        Vector3 planeNormal
    )
    {
        var segments = new Vector3Collection();
        var contourHelper = new ContourHelper(planeOrigin, planeNormal, mesh);
        for (var i = 0; i < mesh.Indices.Count; i += 3)
        {
            contourHelper.ContourFacet(
                (int)mesh.Indices[i],
                (int)mesh.Indices[i + 1],
                (int)mesh.Indices[i + 2],
                out Vector3[] positions,
                out _,
                out _,
                out _
            );

            segments.AddRange(positions);
        }

        return segments;
    }

    /// <summary>
    /// Combines the segments.
    /// </summary>
    /// <param name="segments">
    /// The segments.
    /// </param>
    /// <param name="eps">
    /// The tolerance.
    /// </param>
    /// <returns>
    /// Enumerated connected contour curves.
    /// </returns>
    public static IEnumerable<IList<Vector3>> CombineSegments(IList<Vector3> segments, float eps)
    {
        // This is a simple, slow, naïve method - should be improved:
        // http://stackoverflow.com/questions/1436091/joining-unordered-line-segments
        var curve = new Vector3Collection();
        var curveCount = 0;

        var segmentCount = segments.Count;
        int segment1 = -1,
            segment2 = -1;
        while (segmentCount > 0)
        {
            if (curveCount > 0)
            {
                // Find a segment that is connected to the head of the contour
                segment1 = FindConnectedSegment(segments, curve[0], eps);
                if (segment1 >= 0)
                {
                    if (segment1 % 2 == 1)
                    {
                        curve.Insert(0, segments[segment1 - 1]);
                        segments.RemoveAt(segment1 - 1);
                        segments.RemoveAt(segment1 - 1);
                    }
                    else
                    {
                        curve.Insert(0, segments[segment1 + 1]);
                        segments.RemoveAt(segment1);
                        segments.RemoveAt(segment1);
                    }

                    curveCount++;
                    segmentCount -= 2;
                }

                // Find a segment that is connected to the tail of the contour
                segment2 = FindConnectedSegment(segments, curve[curveCount - 1], eps);
                if (segment2 >= 0)
                {
                    if (segment2 % 2 == 1)
                    {
                        curve.Add(segments[segment2 - 1]);
                        segments.RemoveAt(segment2 - 1);
                        segments.RemoveAt(segment2 - 1);
                    }
                    else
                    {
                        curve.Add(segments[segment2 + 1]);
                        segments.RemoveAt(segment2);
                        segments.RemoveAt(segment2);
                    }

                    curveCount++;
                    segmentCount -= 2;
                }
            }

            if ((segment1 < 0 && segment2 < 0) || segmentCount == 0)
            {
                if (curveCount > 0)
                {
                    yield return curve;
                    curve = new Vector3Collection();
                    curveCount = 0;
                }

                if (segmentCount > 0)
                {
                    curve.Add(segments[0]);
                    curve.Add(segments[1]);
                    curveCount += 2;
                    segments.RemoveAt(0);
                    segments.RemoveAt(0);
                    segmentCount -= 2;
                }
            }
        }
    }

    /// <summary>
    /// Copies the vertex positions of the geometry.
    /// </summary>
    internal static Vector3Collection GetPositions(this Geometry geometry)
    {
        var result = new Vector3Collection(geometry.Vertices.Count);
        foreach (var vertex in geometry.Vertices)
        {
            result.Add(vertex.ToVector3());
        }
        return result;
    }

    /// <summary>
    /// Copies the indices of the geometry.
    /// </summary>
    internal static IntCollection GetTriangleIndices(this Geometry geometry)
    {
        var result = new IntCollection(geometry.Indices.Count);
        foreach (var index in geometry.Indices)
        {
            result.Add((int)index);
        }
        return result;
    }

    /// <summary>
    /// Copies the normals from the vertex properties of the geometry.
    /// </summary>
    internal static Vector3Collection GetNormals(this Geometry geometry)
    {
        var result = new Vector3Collection(geometry.VertexProps.Count);
        foreach (var props in geometry.VertexProps)
        {
            result.Add(props.Normal);
        }
        return result;
    }

    /// <summary>
    /// Copies the first texture coordinates from the vertex properties of the geometry.
    /// </summary>
    internal static Vector2Collection GetTextureCoordinates(this Geometry geometry)
    {
        var result = new Vector2Collection(geometry.VertexProps.Count);
        foreach (var props in geometry.VertexProps)
        {
            result.Add(props.TexCoord);
        }
        return result;
    }

    /// <summary>
    /// Creates a triangle geometry with empty vertex properties.
    /// </summary>
    internal static Geometry CreateFromPositions(FastList<Vector4> vertices, FastList<uint> indices)
    {
        var props = new FastList<VertexProperties>(vertices.Count);
        for (var i = 0; i < vertices.Count; i++)
        {
            props.Add(VertexProperties.Empty);
        }

        var result = new Geometry
        {
            Vertices = vertices,
            VertexProps = props,
            Indices = indices,
        };
        result.UpdateBounds();
        return result;
    }

    /// <summary>
    /// Creates a geometry from the given vertices of another one, keeping all vertex attributes.
    /// </summary>
    /// <param name="source">The geometry to copy the vertices from.</param>
    /// <param name="sourceVertices">The index in <paramref name="source"/> of each new vertex.</param>
    /// <param name="indices">The indices of the new geometry.</param>
    private static Geometry SelectVertices(
        Geometry source,
        IntCollection sourceVertices,
        FastList<uint> indices
    )
    {
        var result = new Geometry(source.Topology)
        {
            Name = source.Name,
            Vertices = Select(source.Vertices, sourceVertices),
            VertexProps = Select(source.VertexProps, sourceVertices),
            VertexColors = Select(source.VertexColors, sourceVertices),
            JointInfluences = Select(source.JointInfluences, sourceVertices),
            Indices = indices,
            HasFlatNormals = source.HasFlatNormals,
            HasGeneratedTangents = source.HasGeneratedTangents,
            GeneratedTangentsUseSecondUv = source.GeneratedTangentsUseSecondUv,
        };
        foreach (var target in source.MorphTargets)
        {
            var newTarget = new MorphTarget(target.Name);
            newTarget.PositionDeltas.AddRange(Select(target.PositionDeltas, sourceVertices));
            newTarget.NormalDeltas.AddRange(Select(target.NormalDeltas, sourceVertices));
            newTarget.TangentDeltas.AddRange(Select(target.TangentDeltas, sourceVertices));
            result.MorphTargets.Add(newTarget);
        }
        result.UpdateBounds();
        return result;
    }

    // An empty list means that the geometry does not have the attribute
    private static FastList<T> Select<T>(FastList<T> source, IntCollection sourceVertices)
    {
        if (source.Count == 0)
        {
            return [];
        }

        var result = new FastList<T>(sourceVertices.Count);
        foreach (var index in sourceVertices)
        {
            result.Add(source[index]);
        }
        return result;
    }

    /// <summary>
    /// Create a 64-bit key from two 32-bit indices
    /// </summary>
    /// <param name="i0">
    /// The i 0.
    /// </param>
    /// <param name="i1">
    /// The i 1.
    /// </param>
    /// <returns>
    /// The create key.
    /// </returns>
    private static ulong CreateKey(uint i0, uint i1)
    {
        return ((ulong)i0 << 32) + i1;
    }

    /// <summary>
    /// Extract two 32-bit indices from the 64-bit key
    /// </summary>
    /// <param name="key">
    /// The key.
    /// </param>
    /// <param name="i0">
    /// The i 0.
    /// </param>
    /// <param name="i1">
    /// The i 1.
    /// </param>
    private static void ReverseKey(ulong key, out uint i0, out uint i1)
    {
        i0 = (uint)(key >> 32);
        i1 = (uint)((key << 32) >> 32);
    }

    /// <summary>
    /// Finds the nearest connected segment to the specified point.
    /// </summary>
    /// <param name="segments">
    /// The segments.
    /// </param>
    /// <param name="point">
    /// The point.
    /// </param>
    /// <param name="eps">
    /// The tolerance.
    /// </param>
    /// <returns>
    /// The index of the nearest point.
    /// </returns>
    private static int FindConnectedSegment(IList<Vector3> segments, Vector3 point, float eps)
    {
        var best = eps;
        var result = -1;
        for (var i = 0; i < segments.Count; i++)
        {
            var v = point - segments[i];
            var ls0 = v.LengthSquared();
            if (ls0 < best)
            {
                result = i;
                best = ls0;
            }
        }

        return result;
    }

    /// <summary>
    /// Remove isolated(not connected to any triangles) vertices
    /// </summary>
    /// <param name="mesh"></param>
    /// <returns></returns>
    public static Geometry RemoveIsolatedVertices(this Geometry mesh)
    {
        var triangleIndices = mesh.GetTriangleIndices();
        var newIndices = new uint[mesh.Vertices.Count];
        foreach (var index in triangleIndices)
        {
            newIndices[index] = 1; // Mark as used
        }

        var sourceVertices = new IntCollection();
        for (var i = 0; i < newIndices.Length; i++)
        {
            if (newIndices[i] != 0)
            {
                newIndices[i] = (uint)sourceVertices.Count;
                sourceVertices.Add(i);
            }
        }

        var indices = new FastList<uint>(triangleIndices.Count);
        foreach (var index in triangleIndices)
        {
            indices.Add(newIndices[index]);
        }

        return SelectVertices(mesh, sourceVertices, indices);
    }

    /// <summary>
    /// Remove isolated(not connected to any triangles) vertices
    /// </summary>
    /// <param name="vertices"></param>
    /// <param name="triangles"></param>
    /// <param name="texture"></param>
    /// <param name="normals"></param>
    /// <param name="verticesOut"></param>
    /// <param name="trianglesOut"></param>
    /// <param name="textureOut"></param>
    /// <param name="normalOut"></param>
    public static void RemoveIsolatedVertices(
        IList<Vector3> vertices,
        IList<int> triangles,
        IList<Vector2>? texture,
        IList<Vector3>? normals,
        out IList<Vector3> verticesOut,
        out IList<int> trianglesOut,
        out IList<Vector2>? textureOut,
        out IList<Vector3>? normalOut
    )
    {
        textureOut = null;
        normalOut = null;
        var tracking = new FastList<IntCollection>(vertices.Count);
        Debug.WriteLine(
            string.Format("NumVert:{0}; NumTriangle:{1};", vertices.Count, triangles.Count)
        );
        for (var i = 0; i < vertices.Count; ++i)
        {
            tracking.Add(new IntCollection());
        }
        for (var i = 0; i < triangles.Count; ++i)
        {
            tracking[triangles[i]].Add(i);
        }

        var vertToRemove = new IntCollection(vertices.Count);
        for (var i = 0; i < vertices.Count; ++i)
        {
            if (tracking[i].Count == 0)
            {
                vertToRemove.Add(i);
            }
        }

        verticesOut = new Vector3Collection(vertices.Count - vertToRemove.Count);
        trianglesOut = new IntCollection(triangles);
        if (texture != null)
        {
            textureOut = new Vector2Collection(vertices.Count - vertToRemove.Count);
        }
        if (normals != null)
        {
            normalOut = new Vector3Collection(vertices.Count - vertToRemove.Count);
        }
        if (vertices.Count == vertToRemove.Count)
        {
            return;
        }
        var counter = 0;
        for (var i = 0; i < vertices.Count; ++i)
        {
            if (counter == vertToRemove.Count || i < vertToRemove[counter])
            {
                verticesOut.Add(vertices[i]);
                if (texture != null)
                {
                    textureOut?.Add(texture[i]);
                }
                if (normals != null)
                {
                    normalOut?.Add(normals[i]);
                }
                foreach (var t in tracking[i])
                {
                    trianglesOut[t] -= counter;
                }
            }
            else
            {
                ++counter;
            }
        }
        Debug.WriteLine(string.Format("Remesh finished. Output NumVert:{0};", verticesOut.Count));
    }

    /// <summary>
    ///
    /// </summary>
    /// <param name="triangles"></param>
    /// <param name="numVerts"></param>
    public static void RemoveOutOfRangeTriangles(this IList<int> triangles, int numVerts)
    {
        var removeOutOfRangeTriangles = new IntCollection();
        for (var i = 0; i < triangles.Count; i += 3)
        {
            if (
                triangles[i] >= numVerts
                || triangles[i + 1] >= numVerts
                || triangles[i + 2] >= numVerts
            )
            {
                removeOutOfRangeTriangles.Add(i);
            }
        }
        if (removeOutOfRangeTriangles.Count > 0)
        {
            removeOutOfRangeTriangles.Reverse();
            foreach (var idx in removeOutOfRangeTriangles)
            {
                removeOutOfRangeTriangles.RemoveRange(idx, 3);
            }
        }
    }
}
