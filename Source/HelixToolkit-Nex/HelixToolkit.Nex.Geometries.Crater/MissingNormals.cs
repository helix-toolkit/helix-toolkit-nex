namespace HelixToolkit.Nex.Geometries;

/// <summary>
/// How normals are generated for a Crater mesh that has none, for example after a repair.
/// </summary>
public enum MissingNormals
{
    /// <summary>
    /// One normal per face. Every triangle gets its own three vertices, see
    /// <see cref="NormalGenerator.ComputeFlatNormals"/>.
    /// </summary>
    Flat,

    /// <summary>
    /// One normal per vertex, averaged over its faces. Keeps the vertices shared, but also rounds sharp edges.
    /// </summary>
    Smooth,
}
