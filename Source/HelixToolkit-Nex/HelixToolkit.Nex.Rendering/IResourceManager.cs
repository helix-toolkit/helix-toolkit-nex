using HelixToolkit.Nex.Rendering.SDF;

namespace HelixToolkit.Nex.Rendering;

public interface IResourceManager : IInitializable
{
    /// <summary>
    /// Gets the current graphics context associated with the operation.
    /// </summary>
    IContext Context { get; }

    /// <summary>
    /// Gets the formats of the render targets shared by the render nodes and materials.
    /// </summary>
    RenderTargetFormats RenderTargetFormats { get; }

    /// <summary>
    /// Gets the event channel of the engine. Changes of its geometries, materials and instancings are
    /// published here, unless a custom manager brings its own channel.
    /// </summary>
    EventChannel Events { get; }

    /// <summary>
    /// Dispatches the queued events of <see cref="Events"/> and of the managers with their own channel.
    /// </summary>
    void ProcessEvents();

    /// <summary>
    /// Gets the material manager used to access and manage materials within the system.
    /// </summary>
    IPBRMaterialManager PBRMaterialManager { get; }

    /// <summary>
    /// Gets the manager responsible for handling point materials in the system.
    /// </summary>
    IPointMaterialManager PointMaterialManager { get; }

    /// <summary>
    /// Gets the manager of the compute shaders for point clouds, or <c>null</c> if they are not supported.
    /// </summary>
    IPointComputeManager? PointComputeManager => null;

    /// <summary>
    /// Gets the manager responsible for handling billboard materials in the system.
    /// </summary>
    IBillboardMaterialManager BillboardMaterialManager { get; }

    /// <summary>
    /// Gets the manager responsible for handling line materials in the system.
    /// </summary>
    ILineMaterialManager LineMaterialManager { get; }

    /// <summary>
    /// Gets the geometry pool for managing geometry resources.
    /// </summary>
    IGeometryManager Geometries { get; }


    /// <summary>
    /// Gets the instancing manager for handling instanced rendering and managing instance data.
    /// </summary>
    IInstancingManager InstancingManager { get; }

    /// <summary>
    /// Gets the material pool for managing material resources.
    /// </summary>
    IPBRMaterialPropertyManager PBRPropertyManager { get; }

    /// <summary>
    /// Gets the repository used to manage and retrieve shader resources.
    /// </summary>
    IShaderRepository ShaderRepository { get; }

    /// <summary>
    /// Gets the sampler repository used to manage and retrieve sampler instances.
    /// </summary>
    ISamplerRepository SamplerRepository { get; }

    /// <summary>
    /// Gets the repository used to access and manage textures.
    /// </summary>
    ITextureRepository TextureRepository { get; }

    /// <summary>
    /// Gets the font atlas repository for caching SDF font atlas instances.
    /// </summary>
    IFontAtlasRepository FontAtlasRepository { get; }

    /// <summary>
    /// Gets the global index data buffer associated with the static mesh.
    /// </summary>
    IStaticMeshIndexData StaticMeshIndexData { get; }

    /// <summary>
    /// Gets the PBR property buffer data.
    /// </summary>
    IPBRPropertyData PBRPropertyData { get; }

    /// <summary>
    /// Gets the mesh info data buffer.
    /// </summary>
    IRenderData MeshInfoData { get; }

    /// <summary>
    /// Update the resource manager, performing necessary updates to GPU resources based on changes in the underlying data.
    /// </summary>
    /// <returns><see langword="false"/> if nothing can be drawn, because required data could not be uploaded.</returns>
    bool Update();
}
