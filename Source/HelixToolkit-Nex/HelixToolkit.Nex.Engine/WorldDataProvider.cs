using HelixToolkit.Nex.Engine.Data;
using HelixToolkit.Nex.Rendering.Gizmos;

namespace HelixToolkit.Nex.Engine;

public sealed class WorldDataProvider : IRenderDataProvider, IDisposable
{
    private static readonly ILogger _logger = LogManager.Create<WorldDataProvider>();
    private static readonly ITracer _tracer = TracerFactory.GetTracer(nameof(WorldDataProvider));
    private readonly FastList<IRenderData> _renderDataList = [];
    private readonly RangeLightData _lightData;
    private readonly DirectionalLightData _directionalLightData;
    private readonly MeshDrawStreamRegistry _meshDrawStreamRegistry;
    private readonly LineDrawStreamRegistry _lineDrawStreamRegistry;
    private readonly PointDrawStreamRegistry _pointDrawStreamRegistry;
    private readonly BillboardData _billboardData;
    private readonly SkinningData _skinningData;
    private readonly PointComputeData _pointComputeData;
    private readonly SceneState _sceneState;
    private readonly GizmoDataProvider _gizmoDataProvider;

    private ulong _engineFrameId;
    private TimeSpan _frameTime;

    public World World { get; } = World.CreateWorld();

    /// <inheritdoc />
    public ulong FrameId { get; private set; }

    /// <inheritdoc />
    public float DeltaTime { get; private set; }

    /// <summary>
    /// Gets or sets the upper limit of <see cref="DeltaTime"/> in seconds, so a simulation does not make a
    /// huge step after the world was not rendered for a while.
    /// </summary>
    public float MaxDeltaTime { get; set; } = 0.1f;

    public IResourceManager ResourceManager { get; }

    public IContext Context => ResourceManager.Context;

    public IRenderData NodeInfos => _sceneState;

    public IRenderData Lights => _lightData;

    public IDirectionalLightData DirectionalLights => _directionalLightData;

    public IDrawStreamRegistry<MeshDraw> MeshDrawStreams => _meshDrawStreamRegistry;

    public IDrawStreamRegistry<LineDraw> LineDrawStreams => _lineDrawStreamRegistry;

    public IDrawStreamRegistry<PointDraw> PointDrawStreams => _pointDrawStreamRegistry;

    public IPBRPropertyData PBRPropertiesBuffer => ResourceManager.PBRPropertyData;

    public IStaticMeshIndexData StaticMeshIndexData => ResourceManager.StaticMeshIndexData;

    public IBillboardData? BillboardData => _billboardData;

    public ISkinningData? SkinningData => _skinningData;

    /// <inheritdoc />
    public IPointComputeData? PointComputeData => _pointComputeData;

    public IRenderData MeshInfos => ResourceManager.MeshInfoData;

    public IGizmoDataProvider GizmoData => _gizmoDataProvider;

    public WorldDataProvider(IServiceProvider services)
    {
        ResourceManager = services.GetRequiredService<IResourceManager>();
        _meshDrawStreamRegistry = new MeshDrawStreamRegistry(Context, World, ResourceManager);
        _lineDrawStreamRegistry = new LineDrawStreamRegistry(Context, World, ResourceManager);
        _pointDrawStreamRegistry = new PointDrawStreamRegistry(Context, World, ResourceManager);
        _lightData = new RangeLightData(Context, World);
        _directionalLightData = new DirectionalLightData(Context, World);
        _billboardData = new BillboardData(Context, World);
        _sceneState = new SceneState(Context, World);
        _skinningData = new SkinningData(Context, World);
        _pointComputeData = new PointComputeData(ResourceManager, World);
        _gizmoDataProvider = new GizmoDataProvider(World);
        _renderDataList.Add(_lightData);
        _renderDataList.Add(_directionalLightData);
        _renderDataList.Add(_billboardData);
    }

    public bool Initialize()
    {
        _logger.LogInformation($"Initializing. {World}");
        using var t = _tracer.BeginScope(nameof(Initialize));
        _sceneState.Initialize();
        if (_skinningData.Initialize().CheckResult() != ResultCode.Ok)
        {
            return false;
        }
        if (_pointComputeData.Initialize().CheckResult() != ResultCode.Ok)
        {
            return false;
        }
        if (_meshDrawStreamRegistry.Initialize().CheckResult() != ResultCode.Ok)
        {
            return false;
        }
        if (_lineDrawStreamRegistry.Initialize().CheckResult() != ResultCode.Ok)
        {
            return false;
        }
        if (_pointDrawStreamRegistry.Initialize().CheckResult() != ResultCode.Ok)
        {
            return false;
        }
        foreach (var item in _renderDataList)
        {
            if (item.Initialize().CheckResult() != ResultCode.Ok)
            {
                return false;
            }
        }
        return true;
    }

    /// <inheritdoc />
    public bool Update(in FrameInfo frame)
    {
        using var t = _tracer.BeginScope(nameof(Update));
        AdvanceFrame(in frame);
        ResourceManager.Update();
        _sceneState.Update();
        // Joint matrices depend on the updated transforms; skinned buffer addresses must be
        // known before the mesh draw streams rebuild their draw commands.
        if (!_skinningData.Update())
        {
            return false;
        }
        // Also before the draw streams, which use the addresses of its buffers
        _pointComputeData.Update(in frame, DeltaTime);
        foreach (var item in _renderDataList)
        {
            if (!item.Update())
            {
                return false;
            }
        }
        if (
            !_meshDrawStreamRegistry.Update()
            || !_lineDrawStreamRegistry.Update()
            || !_pointDrawStreamRegistry.Update()
        )
        {
            return false;
        }
        // Another thread may have finished an upload since the resources were updated, and the draws may use
        // its new size. They need the new buffers then. After the draws, since a buffer that is newer than the
        // size of a draw is large enough, but an older one may not be. Does nothing otherwise.
        ResourceManager.MeshInfoData.Update();
        _gizmoDataProvider.Update();
        return true;
    }

    private void AdvanceFrame(in FrameInfo frame)
    {
        if (FrameId != 0 && frame.Id == _engineFrameId)
        {
            return; // Another viewport of the same frame
        }
        var elapsed = FrameId == 0 ? 0 : (float)(frame.Time - _frameTime).TotalSeconds;
        DeltaTime = Math.Max(0, Math.Min(elapsed, MaxDeltaTime));
        ++FrameId;
        _engineFrameId = frame.Id;
        _frameTime = frame.Time;
    }

    public PBRMaterial? GetMaterial(MaterialTypeId materialType)
    {
        return ResourceManager.PBRMaterialManager.GetMaterial(materialType);
    }

    public Geometry? GetGeometry(uint geometryId)
    {
        return ResourceManager.Geometries.GetGeometryById(geometryId);
    }

    #region IDisposable Support
    private bool _disposedValue;

    private void Dispose(bool disposing)
    {
        if (!_disposedValue)
        {
            if (disposing)
            {
                _meshDrawStreamRegistry.Dispose();
                _lineDrawStreamRegistry.Dispose();
                _pointDrawStreamRegistry.Dispose();
                _sceneState.Dispose();
                _skinningData.Dispose();
                _pointComputeData.Dispose();
                foreach (var data in _renderDataList)
                {
                    data.Dispose();
                }
                World.Dispose();
            }

            // TODO: free unmanaged resources (unmanaged objects) and override finalizer
            // TODO: set large fields to null
            _disposedValue = true;
        }
    }

    // // TODO: override finalizer only if 'Dispose(bool disposing)' has code to free unmanaged resources
    // ~WorldDataProvider()
    // {
    //     // Do not change this code. Put cleanup code in 'Dispose(bool disposing)' method
    //     Dispose(disposing: false);
    // }

    public void Dispose()
    {
        // Do not change this code. Put cleanup code in 'Dispose(bool disposing)' method
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }
    #endregion
}
