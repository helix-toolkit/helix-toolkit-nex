using System.Diagnostics.CodeAnalysis;
using HelixToolkit.Nex.Engine.Data;
using HelixToolkit.Nex.Rendering.SDF;

namespace HelixToolkit.Nex.Engine;

/// <summary>
/// Manages all rendering resources including geometries and materials for the engine.
/// </summary>
/// <remarks>
/// The ResourceManager provides:
/// <list type="bullet">
/// <item>Centralized management of geometries and materials</item>
/// <item>Automatic GPU buffer creation and updates</item>
/// <item>Resource lifecycle management with proper disposal</item>
/// <item>ID-based resource referencing to enable sharing</item>
/// </list>
///
/// <para>
/// <b>Architecture Pattern:</b>
/// Scene nodes store only handles (IDs) to resources, not the actual data.
/// This enables:
/// - Multiple nodes sharing the same geometry/material (memory efficient)
/// - Easy runtime swapping of resources
/// - Better cache performance (data-oriented design)
/// - Simple serialization (just save IDs)
/// </para>
/// </remarks>
[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
public sealed class ResourceManager : Initializable, IResourceManager
{
    private static int _lastEngineId;

    // The channels of the managers, without duplicates
    private readonly EventChannel[] _channels;
    private readonly bool _ownsEvents;

    public IContext Context { get; }

    /// <inheritdoc />
    public RenderTargetFormats RenderTargetFormats { get; }

    /// <summary>
    /// The value of <see cref="Engine.Id"/>. It is assigned here because the services may create the
    /// resource manager, and with it the event channel, before the engine.
    /// </summary>
    internal int EngineId { get; } = NextEngineId();

    /// <inheritdoc />
    public EventChannel Events { get; }

    public IPBRMaterialManager PBRMaterialManager { get; }

    /// <inheritdoc />
    public IGeometryManager Geometries { get; }

    /// <inheritdoc />
    public IPBRMaterialPropertyManager PBRPropertyManager { get; }

    /// <inheritdoc />
    public IPointMaterialManager PointMaterialManager { get; }

    /// <inheritdoc/>
    public IPointComputeManager PointComputeManager { get; }

    IPointComputeManager? IResourceManager.PointComputeManager => PointComputeManager;

    /// <inheritdoc />
    public IBillboardMaterialManager BillboardMaterialManager { get; }

    public ILineMaterialManager LineMaterialManager { get; }

    /// <inheritdoc />>
    public IShaderRepository ShaderRepository { get; }

    /// <inheritdoc />
    public ISamplerRepository SamplerRepository { get; }

    /// <inheritdoc />
    public ITextureRepository TextureRepository { get; }

    /// <inheritdoc />
    public IFontAtlasRepository FontAtlasRepository { get; }

    /// <inheritdoc />
    public IStaticMeshIndexData StaticMeshIndexData { get; }

    /// <inheritdoc />
    public IPBRPropertyData PBRPropertyData { get; }

    /// <inheritdoc />
    public IRenderData MeshInfoData { get; }

    /// <inheritdoc />
    public IInstancingManager InstancingManager { get; }

    public override string Name => nameof(ResourceManager);

    public ResourceManager(IServiceProvider services)
    {
        Context = services.GetRequiredService<IContext>();
        RenderTargetFormats = services.GetService<RenderTargetFormats>() ?? new();
        var events = services.GetService<EventChannel>();
        _ownsEvents = events is null;
        Events = events ?? EventBus.CreateChannel($"{nameof(Engine)}-{EngineId}");
        PBRPropertyManager =
            services.GetService<IPBRMaterialPropertyManager>()
            ?? new PBRMaterialPropertyManager(Events);
        PBRMaterialManager =
            services.GetService<IPBRMaterialManager>()
            ?? new PBRMaterialManager(Context, PBRPropertyManager, RenderTargetFormats);
        Geometries = services.GetService<IGeometryManager>() ?? new GeometryManager(Context, Events);
        InstancingManager = services.GetService<IInstancingManager>() ?? new InstancingManager(Context, Events);
        ShaderRepository =
            services.GetService<IShaderRepository>() ?? new ShaderRepository(Context);
        PointMaterialManager =
            services.GetService<IPointMaterialManager>()
            ?? new PointMaterialManager(Context, ShaderRepository, RenderTargetFormats);
        PointComputeManager =
            services.GetService<IPointComputeManager>() ?? new PointComputeManager(Context);
        BillboardMaterialManager =
            services.GetService<IBillboardMaterialManager>()
            ?? new BillboardMaterialManager(Context, ShaderRepository, RenderTargetFormats);
        LineMaterialManager = services.GetService<ILineMaterialManager>()
            ?? new LineMaterialManager(Context, ShaderRepository, RenderTargetFormats);
        SamplerRepository =
            services.GetService<ISamplerRepository>() ?? new SamplerRepository(Context);
        TextureRepository =
            services.GetService<ITextureRepository>() ?? new TextureRepository(Context);
        FontAtlasRepository =
            services.GetService<IFontAtlasRepository>() ?? new FontAtlasRepository();
        _channels =
        [
            .. new[]
            {
                Events,
                Geometries.Events,
                PBRPropertyManager.Events,
                InstancingManager.Events,
            }.Distinct(),
        ];
        StaticMeshIndexData = new StaticMeshIndexData(this);
        PBRPropertyData = new PBRPropertyData(this);
        MeshInfoData = new MeshInfoData(this);
    }

    internal static int NextEngineId() => Interlocked.Increment(ref _lastEngineId);

    /// <summary>
    /// Gets statistics about resource usage.
    /// </summary>
    public ResourceStatistics GetStatistics()
    {
        return new ResourceStatistics
        {
            GeometryCount = Geometries.Count,
            MaterialCount = PBRMaterialManager.Count,
            MaterialPropertyCount = PBRPropertyManager.Count,
            ShaderCount = ShaderRepository.Count,
            DirtyGeometryCount = Geometries.GetDirtyCount(),
        };
    }

    protected override ResultCode OnInitializing()
    {
        var result = StaticMeshIndexData.Initialize().CheckResult();
        if (result != ResultCode.Ok)
        {
            return result;
        }

        result = PBRPropertyData.Initialize().CheckResult();
        if (result != ResultCode.Ok)
        {
            return result;
        }

        result = MeshInfoData.Initialize().CheckResult();
        if (result != ResultCode.Ok)
        {
            return result;
        }

        return ResultCode.Ok;
    }

    protected override ResultCode OnTearingDown()
    {
        Geometries.Clear();
        PBRPropertyManager.Clear();
        PBRMaterialManager.Clear();
        PointMaterialManager.Clear();
        PointComputeManager.Clear();
        BillboardMaterialManager.Clear();
        LineMaterialManager.Clear();
        ShaderRepository.Clear();
        SamplerRepository.Clear();
        TextureRepository.Clear();
        FontAtlasRepository.Clear();

        StaticMeshIndexData.Teardown().CheckResult();
        MeshInfoData.Teardown().CheckResult();
        PBRPropertyData.Teardown().CheckResult();
        if (_ownsEvents)
        {
            Events.Dispose();
        }
        return ResultCode.Ok;
    }

    /// <inheritdoc />
    public void ProcessEvents()
    {
        foreach (var channel in _channels)
        {
            channel.ProcessEvents();
        }
    }

    public bool Update()
    {
        // Drain any pending GPU mipmap-generation requests on the render thread. Texture creation
        // (async uploads and deferred sync paths) only enqueues these; IContext.GenerateMipmap
        // performs an immediate command-buffer submission and must run here, not on background
        // upload continuations.
        TextureRepository.ProcessPendingMipmapGeneration();
        // Apply any geometry removals that were deferred to a frame boundary before the shared
        // static-mesh index buffer is rebuilt, so the removal and reindex happen consistently.
        Geometries.ProcessPendingRemovals();
        InstancingManager.ProcessPendingRemovals();
        // Update all geometries with dirty buffers
        Geometries.UpdateDirtyBuffers(Context);
        // The draws read all three. Update each of them, so that a failure does not hold back the others.
        var ready = StaticMeshIndexData.Update();
        ready &= PBRPropertyData.Update();
        ready &= MeshInfoData.Update();
        InstancingManager.UploadInstanceBuffers();
        return ready;
    }
}

/// <summary>
/// Contains statistics about resource usage.
/// </summary>
public readonly record struct ResourceStatistics
{
    /// <summary>
    /// Total number of active geometries.
    /// </summary>
    public int GeometryCount { get; init; }

    /// <summary>
    /// Gets the number of material properties.
    /// </summary>
    public int MaterialPropertyCount { get; init; }

    /// <summary>
    /// Total number of active materials.
    /// </summary>
    public int MaterialCount { get; init; }

    /// <summary>
    /// Gets the number of shaders.
    /// </summary>
    public int ShaderCount { get; init; }

    /// <summary>
    /// Number of geometries with dirty buffers that need GPU updates.
    /// </summary>
    public int DirtyGeometryCount { get; init; }
}
