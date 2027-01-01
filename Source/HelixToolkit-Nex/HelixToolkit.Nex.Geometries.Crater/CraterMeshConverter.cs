namespace HelixToolkit.Nex.Geometries;

/// <summary>
/// Converts between <see cref="Geometry"/> and <see cref="CraterMesh"/>.
/// </summary>
/// <remarks>
/// Positions, normals, <see cref="VertexProperties.TexCoord"/>, tangents and vertex colors are converted.
/// Crater has no counterpart for <see cref="VertexProperties.TexCoord1"/>, joint influences and morph
/// targets, so these are lost.
/// </remarks>
public static class CraterMeshConverter
{
    /// <summary>
    /// Copies the geometry into a new Crater mesh. The caller has to dispose the mesh.
    /// </summary>
    /// <param name="geometry">A triangle list, with or without indices.</param>
    /// <exception cref="ArgumentException">The topology is not <see cref="Topology.Triangle"/>.</exception>
    /// <exception cref="InvalidInputException">
    /// The geometry has no vertices, or its arrays do not fit together.
    /// </exception>
    public static CraterMesh ToCraterMesh(this Geometry geometry)
    {
        ArgumentNullException.ThrowIfNull(geometry);
        if (geometry.Topology != Topology.Triangle)
        {
            throw new ArgumentException(
                $"Only triangle lists can be converted, but the topology is {geometry.Topology}.",
                nameof(geometry)
            );
        }

        var vertices = AsSpan(geometry.Vertices);
        var positions = new Vector3[vertices.Length];
        for (var i = 0; i < positions.Length; ++i)
        {
            positions[i] = vertices[i].ToVector3();
        }

        ReadOnlySpan<uint> indices = AsSpan(geometry.Indices);
        if (indices.IsEmpty)
        {
            var sequential = new uint[positions.Length];
            for (var i = 0; i < sequential.Length; ++i)
            {
                sequential[i] = (uint)i;
            }
            indices = sequential;
        }

        // An attribute that was never filled in is left out, so that Crater does not interpolate placeholders
        var props = AsSpan(geometry.VertexProps);
        Vector3[]? normals = null;
        Vector2[]? uvs = null;
        Vector4[]? tangents = null;
        for (var i = 0; i < props.Length; ++i)
        {
            ref readonly var prop = ref props[i];
            if (prop.Normal != Vector3.Zero)
            {
                (normals ??= new Vector3[props.Length])[i] = prop.Normal;
            }
            if (prop.TexCoord != Vector2.Zero)
            {
                (uvs ??= new Vector2[props.Length])[i] = prop.TexCoord;
            }
            if (prop.Tangent.ToVector3() != Vector3.Zero)
            {
                (tangents ??= new Vector4[props.Length])[i] = prop.Tangent;
            }
        }

        return new CraterMesh(
            positions,
            indices,
            normals ?? default(Points),
            uvs,
            AsSpan(geometry.VertexColors),
            tangents
        );
    }

    /// <summary>
    /// Copies the mesh into a new geometry. The mesh is not disposed.
    /// </summary>
    /// <param name="mesh">The mesh to copy.</param>
    /// <param name="missingNormals">How to generate normals if the mesh has none.</param>
    /// <param name="isDynamic">Whether the geometry is going to change, see <see cref="Geometry.IsDynamic"/>.</param>
    public static Geometry ToGeometry(
        this CraterMesh mesh,
        MissingNormals missingNormals = MissingNormals.Flat,
        bool isDynamic = false
    )
    {
        var geometry = new Geometry(Topology.Triangle, isDynamic);
        mesh.CopyTo(geometry, missingNormals);
        return geometry;
    }

    /// <summary>
    /// Replaces the contents of an existing geometry with the mesh and updates its bounds. Use this to show
    /// the result of an interactive cut without creating a new geometry for every step.
    /// </summary>
    /// <remarks>
    /// Call it on the thread that renders the geometry. Joint influences and morph targets are removed,
    /// because they do not fit the new vertices.
    /// </remarks>
    /// <param name="mesh">The mesh to copy.</param>
    /// <param name="geometry">The geometry to fill.</param>
    /// <param name="missingNormals">How to generate normals if the mesh has none.</param>
    /// <exception cref="ArgumentException">The topology is not <see cref="Topology.Triangle"/>.</exception>
    /// <exception cref="InvalidOperationException">
    /// The geometry is static and already belongs to a <see cref="GeometryManager"/>, which relies on its index count.
    /// </exception>
    public static void CopyTo(
        this CraterMesh mesh,
        Geometry geometry,
        MissingNormals missingNormals = MissingNormals.Flat
    )
    {
        ArgumentNullException.ThrowIfNull(mesh);
        ArgumentNullException.ThrowIfNull(geometry);
        if (geometry.Topology != Topology.Triangle)
        {
            throw new ArgumentException(
                $"Only triangle lists can be filled, but the topology is {geometry.Topology}.",
                nameof(geometry)
            );
        }
        if (geometry.Valid && !geometry.IsDynamic)
        {
            throw new InvalidOperationException(
                "A static geometry cannot change after it was added to a geometry manager. Create it as dynamic."
            );
        }

        var count = mesh.VertexCount;
        var vertices = CreateList<Vector4>(count);
        var vertexArray = vertices.GetInternalArray();
        var positions = mesh.Positions.Span;
        for (var i = 0; i < count; ++i)
        {
            vertexArray[i] = new Vector4(positions[i], 1f);
        }

        using var smoothNormals =
            mesh.Normals is null && missingNormals == MissingNormals.Smooth && mesh.TriangleCount > 0
                ? Cpu.VertexNormals(mesh)
                : null;
        var normals = (mesh.Normals ?? smoothNormals) is { } n ? n.Span : default;
        var uvs = mesh.UVs is { } uv ? uv.Span : default;
        var tangents = mesh.Tangents is { } t ? t.Span : default;
        var props = CreateList<VertexProperties>(count);
        var propArray = props.GetInternalArray();
        for (var i = 0; i < count; ++i)
        {
            var normal = normals.IsEmpty ? Vector3.Zero : normals[i];
            propArray[i] = new VertexProperties(
                normal,
                uvs.IsEmpty ? Vector2.Zero : uvs[i],
                tangents.IsEmpty ? VertexProperties.DefaultTangent : CompleteTangent(tangents[i], normal)
            );
        }

        geometry.JointInfluences = [];
        geometry.MorphTargets = [];
        geometry.HasFlatNormals = false;
        geometry.HasGeneratedTangents = false;
        geometry.GeneratedTangentsUseSecondUv = false;
        geometry.Vertices = vertices;
        geometry.VertexProps = props;
        geometry.VertexColors = ToList(mesh.Colors);
        geometry.Indices = ToList(mesh.Indices);
        if (normals.IsEmpty)
        {
            NormalGenerator.ComputeFlatNormals(geometry);
        }

        // Only dynamic geometries mark themselves as dirty
        geometry.MarkDirty(GeometryBufferType.All);
        geometry.UpdateBounds();
        GC.KeepAlive(mesh); // The spans point into its memory
    }

    /// <summary>
    /// Crater leaves the tangents of new surfaces at zero, which breaks normal mapping.
    /// </summary>
    private static Vector4 CompleteTangent(Vector4 tangent, Vector3 normal)
    {
        return tangent.ToVector3().LengthSquared() > 0f || normal == Vector3.Zero
            ? tangent
            : new Vector4(Vector3.Normalize(normal.FindAnyPerpendicular()), 1f);
    }

    private static ReadOnlySpan<T> AsSpan<T>(FastList<T> list)
    {
        return list.GetInternalArray().AsSpan(0, list.Count);
    }

    private static FastList<T> CreateList<T>(int count)
    {
        var list = new FastList<T>(count);
        list.Resize(count);
        return list;
    }

    private static FastList<T> ToList<T>(Values<T>? values)
        where T : unmanaged
    {
        if (values is null)
        {
            return [];
        }
        var list = CreateList<T>(values.Length);
        values.CopyTo(list.GetInternalArray());
        return list;
    }
}
