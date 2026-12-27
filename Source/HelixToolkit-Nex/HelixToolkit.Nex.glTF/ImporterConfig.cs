using HelixToolkit.Nex.Graphics;
using HelixToolkit.Nex.Shaders.Frag;

namespace HelixToolkit.Nex.glTF;

/// <summary>
/// Configuration options for the glTF importer.
/// </summary>
public sealed class ImporterConfig
{
    /// <summary>
    /// Gets or sets the default PBR shading mode for imported materials.
    /// </summary>
    /// <remarks>
    /// This setting determines the default shading mode applied to all materials
    /// during import. Individual materials may override this if specified in the glTF file.
    /// <list type="bullet">
    ///   <item><description><see cref="PBRShadingMode.PBR"/> - Full physically-based rendering (default)</description></item>
    ///   <item><description><see cref="PBRShadingMode.Unlit"/> - No lighting calculations, albedo only</description></item>
    ///   <item><description><see cref="PBRShadingMode.CAD"/> - CAD-style shading with head light and rim enhancement</description></item>
    ///   <item><description><see cref="PBRShadingMode.Flat"/> - Flat shading using geometric normals</description></item>
    ///   <item><description><see cref="PBRShadingMode.Normal"/> - Visualize normals as colors</description></item>
    /// </list>
    /// </remarks>
    public PBRShadingMode DefaultShadingMode { get; set; } = PBRShadingMode.PBR;

    /// <summary>
    /// Gets or sets the default range for point lights when the glTF file does not specify a range.
    /// </summary>
    public float DefaultPointLightRange { get; set; } = 10f;

    /// <summary>
    /// Gets or sets the default range for spot lights when the glTF file does not specify a range.
    /// </summary>
    public float DefaultSpotLightRange { get; set; } = 10f;

    /// <summary>
    /// Gets or sets a value indicating whether point light meshes should be created.
    /// </summary>
    public bool CreatePointLightMeshes { get; set; } = false;

    /// <summary>
    /// Gets or sets the world-space scale applied to the point-light visualization sphere mesh.
    /// </summary>
    public float PointLightMeshSize { get; set; } = 0.1f;

    /// <summary>
    /// Gets or sets a value indicating whether the importer decodes
    /// <c>KHR_draco_mesh_compression</c> primitives. Defaults to <see langword="true"/>.
    /// </summary>
    public bool EnableDracoDecompression { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether the importer processes the
    /// <c>EXT_mesh_gpu_instancing</c> extension. Defaults to <see langword="true"/>.
    /// </summary>
    public bool EnableMeshGpuInstancing { get; set; } = true;

    /// <summary>
    /// Gets or sets the winding order that defines front-facing triangles in the output geometry.
    /// Defaults to <see cref="WindingMode.CCW"/>, which is the glTF convention, so no change is made.
    /// </summary>
    /// <remarks>
    /// When set to <see cref="WindingMode.CW"/>, the indices of every triangle-list primitive are
    /// reversed on import.
    /// Triangle strips are left unchanged.
    /// </remarks>
    public WindingMode WindingOrder { get; set; } = WindingMode.CCW;

    /// <summary>
    /// Gets or sets a value indicating whether the importer converts glTF animations into
    /// <see cref="Scene.AnimationClip"/>s exposed by <see cref="ImportResult.Animations"/>.
    /// Defaults to <see langword="true"/>.
    /// </summary>
    public bool ImportAnimations { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether a glTF file may reference buffers and images outside
    /// its own directory, through absolute paths or paths containing <c>..</c>. Defaults to
    /// <see langword="false"/>.
    /// </summary>
    /// <remarks>
    /// Enable this only for trusted files: a malicious file could otherwise read any file the
    /// process can access or, with a UNC path, connect to a remote server.
    /// </remarks>
    public bool AllowExternalFilesOutsideModelDirectory { get; set; } = false;

    /// <summary>
    /// Gets or sets the largest element count accepted for an accessor without a buffer view.
    /// Defaults to 1,048,576.
    /// </summary>
    /// <remarks>
    /// Such accessors are filled with zeros, so their count is not limited by the size of the file
    /// and a tiny file could otherwise allocate gigabytes.
    /// </remarks>
    public int MaxBufferlessAccessorCount { get; set; } = 1 << 20;

    /// <summary>
    /// Gets a default configuration with standard settings.
    /// </summary>
    public static ImporterConfig Default => new();
}
