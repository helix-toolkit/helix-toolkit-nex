using HelixToolkit.Nex.ECS;
using HelixToolkit.Nex.Rendering.DataEntries;
using HelixToolkit.Nex.Rendering.Gizmos;

namespace HelixToolkit.Nex.Rendering;

public interface IRenderData : IInitializable
{
    BufferHandle Buffer { get; }
    ulong GpuAddress { get; }
    uint Stride { get; }
    uint Count { get; }
    bool Update();
}

public interface IPBRPropertyData : IRenderData
{
    // Additional properties or methods specific to PBR material properties can be defined here.
}

/// <summary>
/// Directional light data: the GPU buffer plus a CPU copy of the uploaded lights, used by CPU-side
/// passes such as fitting the cascaded shadow map to the shadow-casting light.
/// </summary>
public interface IDirectionalLightData : IRenderData
{
    /// <summary>
    /// Gets the directional lights as last uploaded to <see cref="IRenderData.Buffer"/>, with directions
    /// in world space. <see cref="DirectionalLights.LightCount"/> equals <see cref="IRenderData.Count"/>.
    /// </summary>
    DirectionalLights Lights { get; }
}

public interface IStaticMeshIndexData : IRenderData
{
    /// <summary>
    /// Gets a number that changes every time the shared index buffer is packed again. Anything that
    /// cached a <see cref="Geometry.IndexOffset"/> must read it again when this changes.
    /// </summary>
    ulong LayoutVersion { get; }
}

/// <summary>
/// Provides access to collected billboard data for GPU rendering.
/// <para>
/// The data provider collects all <c>BillboardComponent</c> entities each frame,
/// packs their data into a contiguous GPU buffer, and tracks per-entity
/// dispatch information so the compute shader can stamp the correct entity ID.
/// </para>
/// </summary>
public interface IBillboardData : IRenderData
{
    /// <summary>
    /// Gets the dictionary which contains per-material billboard data entries
    /// keyed by their material type ID.
    /// </summary>
    IReadOnlyDictionary<MaterialTypeId, BillboardDataEntry> Data { get; }

    /// <summary>
    /// Gets the total number of billboards in the collection.
    /// </summary>
    uint TotalBillboardCount { get; }
}

/// <summary>
/// A deformed (skinned and/or morphed) mesh to be processed by the deformation compute pass this frame.
/// At least one of <paramref name="Skinning"/> and <paramref name="Morphing"/> is set.
/// </summary>
/// <param name="Skinning">The skinning instance owning the joint, palette and output buffers, or null when the mesh is only morphed.</param>
/// <param name="Morphing">The morphing instance owning the weight buffer, or null when the mesh is only skinned. Owns the output buffers when the mesh is not skinned.</param>
/// <param name="Geometry">The bind-pose geometry providing vertices, joint influences and morph targets.</param>
public readonly record struct SkinningDispatch(Skinning? Skinning, Morphing? Morphing, Geometry Geometry)
{
    /// <summary>
    /// Initializes a dispatch of a mesh that is only skinned.
    /// </summary>
    public SkinningDispatch(Skinning skinning, Geometry geometry)
        : this(skinning, null, geometry) { }

    /// <summary>
    /// Gets the buffer receiving the deformed vertex positions.
    /// </summary>
    public BufferResource OutputVertexBuffer =>
        Skinning?.SkinnedVertexBuffer ?? Morphing!.MorphedVertexBuffer;

    /// <summary>
    /// Gets the buffer receiving the deformed vertex properties. May be a null buffer.
    /// </summary>
    public BufferResource OutputVertexPropsBuffer =>
        Skinning?.SkinnedVertexPropsBuffer ?? Morphing!.MorphedVertexPropsBuffer;

    /// <summary>
    /// Gets the number of deformed vertices.
    /// </summary>
    public int VertexCount => Skinning?.VertexCount ?? Morphing!.VertexCount;
}

/// <summary>
/// Provides the deformed meshes of a world for the deformation (morph target and skinning) compute pass.
/// <para>
/// The data provider collects all mesh entities with a <see cref="Components.MeshDrawInfo.Skinning"/>
/// or a <see cref="Components.MeshDrawInfo.Morphing"/> each frame, uploads their joint matrices and
/// morph weights when they change, and makes sure their output buffers exist.
/// </para>
/// </summary>
public interface ISkinningData : IRenderData
{
    /// <summary>
    /// Gets the deformed meshes ready for the deformation compute pass this frame.
    /// </summary>
    ReadOnlySpan<SkinningDispatch> Dispatches { get; }
}

/// <summary>
/// Provides the work of the <see cref="ComputeNodes.PointComputeNode"/>.
/// </summary>
public interface IPointComputeData
{
    /// <summary>
    /// Gets the compute shaders to run for the current viewport. Those that another viewport of the frame has
    /// already recorded are not included.
    /// </summary>
    ReadOnlySpan<PointComputeDispatch> Dispatches { get; }

    /// <summary>
    /// Gets or sets whether the renderer has an enabled <see cref="ComputeNodes.PointComputeNode"/>. The
    /// renderer sets it before each update. The original points are drawn if it is <c>false</c>.
    /// </summary>
    bool IsNodeEnabled { get; set; }

    /// <summary>
    /// Called by the renderer when it has discarded the command buffer of the current viewport. The next
    /// viewport must run the <see cref="Dispatches"/> again.
    /// </summary>
    void OnCommandsDiscarded();
}

public interface IRenderDataProvider
{
    World World { get; }

    /// <summary>
    /// Gets the shared resource manager.
    /// </summary>
    IResourceManager ResourceManager { get; }

    /// <summary>
    /// Gets renderable node information for all renderable entities in current world. This includes data such as entity IDs, transforms, and enabled states,
    /// </summary>
    IRenderData NodeInfos { get; }

    /// <summary>
    /// Gets the collection of range light (point light, spot light) sources used for rendering the scene.
    /// </summary>
    IRenderData Lights { get; }

    /// <summary>
    /// Gets the collection of directional light data used for rendering.
    /// </summary>
    IDirectionalLightData DirectionalLights { get; }

    /// <summary>
    /// Gets the collection of mesh information used for rendering.
    /// </summary>
    IRenderData MeshInfos { get; }

    /// <summary>
    /// Gets the mesh draw stream registry that manages all draw streams for rendering mesh geometry.
    /// </summary>
    IDrawStreamRegistry<MeshDraw> MeshDrawStreams { get; }

    /// <summary>
    /// Gets the line draw stream registry that manages all draw streams for rendering lines.
    /// </summary>
    IDrawStreamRegistry<LineDraw> LineDrawStreams { get; }

    /// <summary>
    /// Gets the point draw stream registry that manages all draw streams for rendering points.
    /// </summary>
    IDrawStreamRegistry<PointDraw> PointDrawStreams { get; }

    /// <summary>
    /// Gets the shared index buffer used for rendering static mesh geometry.
    /// </summary>
    IStaticMeshIndexData StaticMeshIndexData { get; }

    /// <summary>
    /// Gets the buffer containing all physically based rendering (PBR) material properties for use in rendering operations.
    /// </summary>
    IPBRPropertyData PBRPropertiesBuffer { get; }

    /// <summary>
    /// Gets the billboard data collected from all <c>BillboardComponent</c> entities.
    /// Returns <see langword="null"/> if no billboard data provider is registered.
    /// </summary>
    IBillboardData? BillboardData { get; }

    /// <summary>
    /// Gets the skinned mesh data processed by the skinning compute pass.
    /// Returns <see langword="null"/> if no skinning data provider is registered.
    /// </summary>
    ISkinningData? SkinningData { get; }

    /// <summary>
    /// Gets the point clouds with a compute shader, or <c>null</c> if they are not supported.
    /// </summary>
    IPointComputeData? PointComputeData => null;

    /// <summary>
    /// Gets the gizmo data provider that collects all <see cref="GizmoDrawInfo"/> entities each frame for rendering gizmos in the scene.
    /// </summary>
    IGizmoDataProvider GizmoData { get; }

    /// <summary>
    /// Retrieves a PBRMaterial based on the specified material type identifier.
    /// </summary>
    /// <param name="materialType">The identifier of the material type to retrieve.</param>
    /// <returns>A <see cref="PBRMaterial"/> object corresponding to the specified material type,  or <see langword="null"/> if
    /// the material type is not found.</returns>
    PBRMaterial? GetMaterial(MaterialTypeId materialType);

    /// <summary>
    /// Initializes the current entity using the specified context.
    /// </summary>
    /// <param name="context"></param>
    /// <returns></returns>
    bool Initialize();

    /// <summary>
    /// Gets the number of the current frame of this world. It advances at most once per displayed frame,
    /// however many viewports render the world, and is 0 before the first <see cref="Update"/>. Use it to
    /// run work once per frame, such as a simulation step.
    /// </summary>
    ulong FrameId { get; }

    /// <summary>
    /// Gets the time in seconds between the previous and the current frame of this world. It is the same
    /// for all viewports of a frame, 0 in the first frame, and limited after a long pause.
    /// </summary>
    float DeltaTime { get; }

    /// <summary>
    /// Updates the render data. Called for every viewport that renders the world, so it can run several
    /// times per displayed frame.
    /// </summary>
    /// <param name="frame">
    /// The displayed frame the viewport belongs to. <see cref="FrameId"/> advances if its
    /// <see cref="FrameInfo.Id"/> differs from the one of the previous call.
    /// </param>
    /// <returns><see langword="true"/> if the update was successful; otherwise, <see langword="false"/>.</returns>
    bool Update(in FrameInfo frame);

    /// <summary>
    /// Retrieves the <see cref="Geometry"/> instance associated with the specified geometry identifier.
    /// </summary>
    /// <param name="geometryId">The unique identifier of the geometry to retrieve.</param>
    /// <returns>The <see cref="Geometry"/> corresponding to <paramref name="geometryId"/>, or <see langword="null"/> if no
    /// geometry with the specified identifier exists.</returns>
    Geometry? GetGeometry(uint geometryId);
}
