using HelixToolkit.Nex.ECS.Events;

namespace HelixToolkit.Nex.Engine.Data;

/// <summary>
/// Collects the point clouds of a world with a <see cref="PointDrawInfo.Compute"/>, creates their output
/// buffers and prepares the work of the <c>PointComputeNode</c>.
/// </summary>
/// <remarks>
/// Must be updated before the point draw streams, so their draw commands use new buffers in the same frame.
/// </remarks>
internal sealed class PointComputeData(IResourceManager resourceManager, World world)
    : Initializable,
        IPointComputeData
{
    private static readonly ITracer _tracer = TracerFactory.GetTracer(nameof(PointComputeData));
    private static readonly ILogger _logger = LogManager.Create<PointComputeData>();

    // The addresses that the draw command of each entity uses
    private readonly Dictionary<Entity, (ulong Vertices, ulong Colors)> _entities = [];
    private readonly FastList<(Entity Entity, (ulong, ulong) Addresses)> _changed = [];

    // The geometry of each instance that was visited by the current update
    private readonly Dictionary<PointCompute, Geometry> _visited = [];
    private readonly HashSet<PointCompute> _sharedWarned = [];
    private readonly FastList<PointComputeDispatch> _dispatches = [];
    private EntityCollection? _collection;
    private IComponents<PointDrawInfo>? _points;

    public override string Name => nameof(PointComputeData);

    public bool IsNodeEnabled { get; set; }

    public ReadOnlySpan<PointComputeDispatch> Dispatches =>
        _dispatches.GetInternalArray().AsSpan(0, _dispatches.Count);

    protected override ResultCode OnInitializing()
    {
        _collection = world
            .CreateCollection()
            .Has<NodeInfo>()
            .Has<PointDrawInfo>()
            .Has<WorldTransform>()
            .Has<Renderable>()
            .Build();
        _points = world.GetComponents<PointDrawInfo>();
        _collection.EntityAdded += OnEntityAdded;
        _collection.EntityRemoved += OnEntityRemoved;
        _collection.EntityChanged += OnEntityChanged;
        foreach (var entity in _collection)
        {
            OnEntityAdded(this, entity);
        }
        return ResultCode.Ok;
    }

    protected override ResultCode OnTearingDown()
    {
        Disposer.DisposeAndRemove(ref _collection);
        _points = null;
        _entities.Clear();
        _changed.Clear();
        _visited.Clear();
        _sharedWarned.Clear();
        ClearDispatches();
        return ResultCode.Ok;
    }

    private void OnEntityAdded(object? sender, Entity entity)
    {
        if (_points![entity].Compute is null)
        {
            _entities.Remove(entity);
        }
        else
        {
            _entities.TryAdd(entity, default);
        }
    }

    private void OnEntityChanged(object? sender, EntityChangedEvent e) => OnEntityAdded(sender, e.Entity);

    private void OnEntityRemoved(object? sender, Entity entity) => _entities.Remove(entity);

    private void ClearDispatches()
    {
        // Do not keep the instances alive
        _dispatches.GetInternalArray().AsSpan(0, _dispatches.Count).Clear();
        _dispatches.Clear();
    }

    public void OnCommandsDiscarded()
    {
        foreach (ref readonly var dispatch in Dispatches)
        {
            dispatch.Compute.DiscardRecorded();
        }
    }

    /// <param name="frame">The displayed frame of the engine.</param>
    /// <param name="deltaTime">The time since the previous frame of the world.</param>
    public void Update(in FrameInfo frame, float deltaTime)
    {
        ClearDispatches();
        if (_entities.Count == 0 || _points is null)
        {
            return;
        }
        using var t = _tracer.BeginScope(nameof(Update));
        _visited.Clear();
        _changed.Clear();
        foreach (var (entity, previous) in _entities)
        {
            if (!entity.Valid)
            {
                continue;
            }
            ref var info = ref _points[entity];
            var compute = info.Compute!;
            var geometry = info.Geometry;
            if (geometry is { Valid: true } && entity.Get<NodeInfo>().Enabled)
            {
                if (_visited.TryAdd(compute, geometry))
                {
                    Prepare(compute, geometry, in frame, deltaTime);
                }
                else if (!ReferenceEquals(_visited[compute], geometry) && _sharedWarned.Add(compute))
                {
                    _logger.LogWarning(
                        "A PointCompute with shader {SHADER} is shared by point clouds with different geometries. Entity {ENTITY} draws its original points.",
                        compute.Shader.Name,
                        entity
                    );
                }
            }
            var addresses = compute.HasOutput(geometry)
                ? (compute.VertexBuffer.GpuAddress, compute.ColorBuffer.GpuAddress)
                : default;
            if (addresses != previous)
            {
                _changed.Add((entity, addresses));
            }
        }
        _visited.Clear();

        // After the loop, since the change event updates the entities
        foreach (var (entity, addresses) in _changed)
        {
            _entities[entity] = addresses;
            entity.NotifyComponentChanged<PointDrawInfo>();
        }
    }

    private void Prepare(PointCompute compute, Geometry geometry, in FrameInfo frame, float deltaTime)
    {
        if (
            compute.IsDisposed
            || geometry.UploadedVertexCount == 0
            || geometry.HasPendingBufferUpdate
            || !geometry.VertexBuffer.Valid
        )
        {
            return;
        }
        var pipeline = IsNodeEnabled
            ? resourceManager.PointComputeManager?.GetPipeline(compute.Shader) ?? default
            : default;
        if (!pipeline.Valid)
        {
            compute.ReleaseOutput(); // Nothing would fill the buffers
            return;
        }
        if (
            compute.TryPrepare(
                resourceManager.Context,
                geometry,
                pipeline,
                in frame,
                deltaTime,
                out var dispatch
            ) && !compute.IsRecorded(in dispatch)
        )
        {
            _dispatches.Add(dispatch);
        }
    }
}
