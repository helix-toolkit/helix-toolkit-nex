namespace HelixToolkit.Nex.Geometries;

/// <summary>
/// Cuts, joins and repairs <see cref="Geometry"/> objects with the CPU engine of Crater.
/// </summary>
/// <remarks>
/// Every method leaves its inputs unchanged, returns new geometries and throws a <see cref="CraterException"/>
/// if Crater cannot do it. Geometries without vertices are allowed and have no volume. If an input has tangents,
/// the result of everything but <see cref="Repair"/> has them, too. Each call converts to a Crater mesh and back. To run several operations in a row, or
/// one that is not listed here, convert once with <see cref="CraterMeshConverter.ToCraterMesh"/>, call
/// <see cref="Cpu"/> or <see cref="Gpu"/>, and finish with <see cref="CraterMeshConverter.ToGeometry"/>.
/// </remarks>
public static class CraterGeometryExtensions
{
    /// <summary>
    /// Removes the volume of <paramref name="tool"/> from the geometry.
    /// </summary>
    /// <param name="geometry">The geometry to cut. It has to be closed, unless the settings allow open meshes.</param>
    /// <param name="tool">The geometry to cut with. It has to be closed, too.</param>
    /// <param name="toolTransform">
    /// Places the tool in the local space of <paramref name="geometry"/>. For two objects in a scene this is
    /// <c>toolWorld * inverse(geometryWorld)</c>. <see langword="null"/> leaves the tool where it is.
    /// </param>
    /// <param name="settings">The settings of Crater, or <see langword="null"/> for the defaults.</param>
    /// <exception cref="OpenMeshException">One of the geometries is not closed.</exception>
    public static Geometry Subtract(
        this Geometry geometry,
        Geometry tool,
        Matrix4x4? toolTransform = null,
        SubtractSettings? settings = null
    )
    {
        if (IsAnyEmpty(geometry, tool))
        {
            return Copy(geometry);
        }
        using var body = geometry.ToCraterMesh();
        using var cutter = tool.ToCraterMesh();
        using var result = Cpu.Subtract(body, Place(cutter, toolTransform), settings);
        return ToGeometry(result, body, cutter);
    }

    /// <summary>
    /// Joins the volumes of both geometries.
    /// </summary>
    /// <inheritdoc cref="Subtract" path="/exception"/>
    /// <param name="geometry">The first geometry.</param>
    /// <param name="other">The second geometry.</param>
    /// <param name="otherTransform">Places <paramref name="other"/> in the local space of <paramref name="geometry"/>.</param>
    /// <param name="settings">The settings of Crater, or <see langword="null"/> for the defaults.</param>
    public static Geometry Union(
        this Geometry geometry,
        Geometry other,
        Matrix4x4? otherTransform = null,
        UnionSettings? settings = null
    )
    {
        if (IsAnyEmpty(geometry, other))
        {
            return IsEmpty(geometry) ? Copy(other, otherTransform) : Copy(geometry);
        }
        using var first = geometry.ToCraterMesh();
        using var second = other.ToCraterMesh();
        using var result = Cpu.Union(first, Place(second, otherTransform), settings);
        return ToGeometry(result, first, second);
    }

    /// <summary>
    /// Keeps only the volume that both geometries share.
    /// </summary>
    /// <inheritdoc cref="Subtract" path="/exception"/>
    /// <param name="geometry">The first geometry.</param>
    /// <param name="other">The second geometry.</param>
    /// <param name="otherTransform">Places <paramref name="other"/> in the local space of <paramref name="geometry"/>.</param>
    /// <param name="settings">The settings of Crater, or <see langword="null"/> for the defaults.</param>
    public static Geometry Intersect(
        this Geometry geometry,
        Geometry other,
        Matrix4x4? otherTransform = null,
        IntersectSettings? settings = null
    )
    {
        if (IsAnyEmpty(geometry, other))
        {
            return new Geometry(Topology.Triangle);
        }
        using var first = geometry.ToCraterMesh();
        using var second = other.ToCraterMesh();
        using var result = Cpu.Intersect(first, Place(second, otherTransform), settings);
        return ToGeometry(result, first, second);
    }

    /// <summary>
    /// Cuts the geometry in two along a plane. By default both halves are closed with a flat face.
    /// </summary>
    /// <param name="geometry">
    /// The geometry to cut. It has to be closed, unless <see cref="SplitSettings.Cap"/> is <see langword="false"/>.
    /// </param>
    /// <param name="plane">The plane in the local space of the geometry. Its normal does not need unit length.</param>
    /// <param name="settings">The settings of Crater, or <see langword="null"/> for the defaults.</param>
    /// <returns>
    /// The part that the normal points to and the other one. A side without any triangles is <see langword="null"/>.
    /// </returns>
    /// <exception cref="ArgumentException">The plane has no normal.</exception>
    /// <exception cref="OpenMeshException">The geometry is not closed.</exception>
    public static (Geometry? Front, Geometry? Back) Split(
        this Geometry geometry,
        Plane plane,
        SplitSettings? settings = null
    )
    {
        var lengthSquared = plane.Normal.LengthSquared();
        if (lengthSquared <= 0f || !float.IsFinite(lengthSquared))
        {
            throw new ArgumentException("The plane needs a normal.", nameof(plane));
        }
        if (IsEmpty(geometry))
        {
            return (null, null);
        }
        using var mesh = geometry.ToCraterMesh();
        using var halves = Cpu.Split(mesh, plane.Normal * (-plane.D / lengthSquared), plane.Normal, settings);
        return (ToGeometryOrNull(halves.Front), ToGeometryOrNull(halves.Back));
    }

    /// <summary>
    /// Joins loose triangles, removes duplicates, fills holes and turns every face outwards, so that the
    /// geometry can be used with <see cref="Subtract"/>, <see cref="Union"/> and <see cref="Intersect"/>.
    /// </summary>
    /// <remarks>Crater drops texture coordinates and colors here. The normals are generated again.</remarks>
    /// <param name="geometry">The geometry to repair.</param>
    /// <param name="settings">The settings of Crater, or <see langword="null"/> for the defaults.</param>
    /// <param name="missingNormals">How to generate the normals.</param>
    public static Geometry Repair(
        this Geometry geometry,
        RepairSettings? settings = null,
        MissingNormals missingNormals = MissingNormals.Flat
    )
    {
        if (IsEmpty(geometry))
        {
            return new Geometry(Topology.Triangle);
        }
        using var mesh = geometry.ToCraterMesh();
        using var result = Cpu.Repair(mesh, settings);
        using var repaired = result.Mesh;
        return repaired.ToGeometry(missingNormals);
    }

    /// <summary>
    /// Reduces the number of triangles while keeping the shape. Tangents are generated again.
    /// </summary>
    /// <param name="geometry">The geometry to simplify.</param>
    /// <param name="ratio">The share of triangles to keep, above 0 and up to 1.</param>
    public static Geometry Simplify(this Geometry geometry, double ratio)
    {
        return geometry.Simplify(new SimplifySettings { Ratio = ratio });
    }

    /// <summary>
    /// Reduces the number of triangles while keeping the shape. Tangents are generated again.
    /// </summary>
    /// <param name="geometry">The geometry to simplify.</param>
    /// <param name="settings">The settings of Crater, such as how many triangles to keep.</param>
    public static Geometry Simplify(this Geometry geometry, SimplifySettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (IsEmpty(geometry))
        {
            return new Geometry(Topology.Triangle);
        }
        using var mesh = geometry.ToCraterMesh();
        using var result = Cpu.Simplify(mesh, settings);
        return ToGeometry(result, mesh);
    }

    /// <summary>
    /// Checks both geometries in any case, so that an invalid second one is reported even if the first one is empty.
    /// </summary>
    private static bool IsAnyEmpty(Geometry first, Geometry second)
    {
        var isFirstEmpty = IsEmpty(first);
        var isSecondEmpty = IsEmpty(second);
        return isFirstEmpty || isSecondEmpty;
    }

    /// <summary>
    /// Crater does not accept a mesh without vertices, but a cut that removes everything results in one.
    /// </summary>
    /// <exception cref="ArgumentException">The topology is not <see cref="Topology.Triangle"/>.</exception>
    private static bool IsEmpty(Geometry geometry)
    {
        ArgumentNullException.ThrowIfNull(geometry);
        if (geometry.Topology != Topology.Triangle)
        {
            throw new ArgumentException(
                $"Only triangle lists are supported, but the topology is {geometry.Topology}.",
                nameof(geometry)
            );
        }
        return geometry.Vertices.Count == 0;
    }

    private static Geometry Copy(Geometry geometry, Matrix4x4? transform = null)
    {
        if (IsEmpty(geometry))
        {
            return new Geometry(Topology.Triangle);
        }
        using var mesh = geometry.ToCraterMesh();
        if (transform is not { } place)
        {
            return mesh.ToGeometry();
        }
        using var placed = mesh.Transform(place);
        return ToGeometry(placed, mesh);
    }

    /// <summary>
    /// Converts the result of an operation. Crater drops the tangents if only one input has them.
    /// </summary>
    private static Geometry ToGeometry(CraterMesh result, CraterMesh input, CraterMesh? otherInput = null)
    {
        var geometry = result.ToGeometry();
        if (result.Tangents is null && (input.Tangents ?? otherInput?.Tangents) is not null)
        {
            TangentGenerator.ComputeTangents(geometry);
        }
        return geometry;
    }

    private static Placed Place(CraterMesh mesh, Matrix4x4? transform)
    {
        return transform is { } place ? new Placed(mesh, place) : mesh;
    }

    private static Geometry? ToGeometryOrNull(CraterMesh? mesh)
    {
        return mesh is null || mesh.TriangleCount == 0 ? null : mesh.ToGeometry();
    }
}
