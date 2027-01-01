using System.Diagnostics.CodeAnalysis;

namespace HelixToolkit.Nex.Engine.Data;

internal abstract class DrawStreamBase<
            DRAW_TYPE, [DynamicallyAccessedMembers(
            DynamicallyAccessedMemberTypes.PublicFields
                | DynamicallyAccessedMemberTypes.NonPublicFields
        )] COMP_TYPE> : Initializable, IDrawStream<DRAW_TYPE>
    where DRAW_TYPE : unmanaged
{
    private readonly ILogger _logger;
    private readonly ITracer _tracer;
    public readonly IContext Context;
    public readonly World World;

    // GPU buffer (ring buffer for multi-frame-in-flight)
    private RingElementBuffer<DRAW_TYPE>? _buffer;
    private readonly HashSet<Entity> _entities = [];
    private readonly int _initialCapacity;
    private readonly IResourceManager? _resourceManager;

    // CPU-side draw storage grouped by material type for sorted upload
    private readonly Dictionary<MaterialTypeId, FastList<DRAW_TYPE>> _drawsByMaterial = [];
    protected IReadOnlyDictionary<MaterialTypeId, FastList<DRAW_TYPE>> DrawsByMaterial =>
        _drawsByMaterial;

    private readonly Dictionary<MaterialTypeId, DrawRange> _materialRanges = [];

    private readonly FastList<MaterialTypeId> _materialTypes = [];

    // ECS references
    protected IComponents<COMP_TYPE> _components;
    protected IComponents<Renderable> _renderables;

    // Change tracking
    private readonly HashSet<Entity> _pendingUpdates = [];
    private long _lastDataChangeTicks = Stopwatch.GetTimestamp();
    private long _lastBufferUploadTicks = 0;
    private volatile bool _needsRebuild = true;
    private IEventSubscription? _instChangeSub;

    // Finds the draws of the geometries whose element count changed (see IGeometryManager.ElementCountVersion)
    private ulong _elementCountVersion;
    private readonly List<Geometry> _changedGeometries = [];
    private readonly Dictionary<Geometry, HashSet<Entity>> _entitiesByGeometry = new(
        ReferenceEqualityComparer.Instance
    );
    private readonly Dictionary<Entity, Geometry> _geometryByEntity = [];

    // Content versions of the GPU ring slots (see RingElementBuffer.CurrentVersion). Each rebuild and
    // each batch of incremental updates gets a new version; _drawVersions[i] is the version that last
    // changed draw i. A slot whose version predates the last rebuild needs a full upload; otherwise it
    // only needs the draws changed after its version.
    private ulong _version;
    private ulong _rebuildVersion;
    private readonly FastList<ulong> _drawVersions = [];

    #region IDrawStream Properties

    public DrawStreamName StreamName { get; }
    public DrawStreamType StreamType { get; }
    public DrawStreamVariants Variants { get; }
    public bool IsInstancing => Variants.HasAllFlags(DrawStreamVariants.Instancing);
    public bool IsDynamic => Variants.HasAllFlags(DrawStreamVariants.Dynamic);
    public IndexBufferStrategy IndexBufferStrategy =>
        IsDynamic ? IndexBufferStrategy.PerDraw : IndexBufferStrategy.Shared;
    #endregion

    #region IRenderData Properties

    public BufferHandle Buffer => _buffer?.Buffer ?? BufferHandle.Null;
    public ulong GpuAddress => _buffer?.GpuAddress ?? 0;
    public abstract uint Stride { get; }
    public uint Count { get; private set; }
    public override string Name { get; }

    #endregion

    public DrawStreamBase(
        IContext context,
        World world,
        DrawStreamType type,
        DrawStreamName name,
        ILogger logger,
        IResourceManager? resourceManager = null,
        int initialCapacity = 0
    )
    {
        _resourceManager = resourceManager;
        _logger = logger;
        Context = context;
        World = world;
        StreamType = type;
        StreamName = name;
        Variants = name.GetVariants();
        _initialCapacity = initialCapacity;
        _tracer = TracerFactory.GetTracer($"{StreamType}_{name}");
        Name = name.ToString();
        _components = world.GetComponents<COMP_TYPE>();
        _renderables = world.GetComponents<Renderable>();
    }

    #region IDrawStream Methods

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ReadOnlySpan<MaterialTypeId> GetMaterialTypes() =>
        _materialTypes.GetInternalArray().AsSpan(0, _materialTypes.Count);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public DrawRange GetRangeByMaterial(MaterialTypeId materialType)
    {
        return _materialRanges.TryGetValue(materialType, out var range) ? range : DrawRange.Zero;
    }

    public bool TryGetDraw(int drawIndex, out DRAW_TYPE draw)
    {
        if (drawIndex < 0 || drawIndex >= (int)Count)
        {
            draw = default;
            return false;
        }
        // Walk material ranges to find which list contains this index
        foreach (var (matId, range) in _materialRanges.AsValueEnumerable())
        {
            if (drawIndex >= (int)range.Start && drawIndex < (int)range.End)
            {
                var list = _drawsByMaterial[matId];
                draw = list[drawIndex - (int)range.Start];
                return true;
            }
        }
        draw = default;
        return false;
    }

    public (DRAW_TYPE Draw, int SlotIndex) GetDraw(Entity entity)
    {
        if (!_entities.Contains(entity) || !entity.Has<Renderable>())
        {
            return (default, -1);
        }
        ref var renderable = ref _renderables[entity];
        if (
            renderable.DrawCmdIndex < 0
            || renderable.DrawVariants != (uint)Variants
            || renderable.DrawType != (uint)StreamType
        )
        {
            return (default, -1);
        }
        var drawIndex = renderable.DrawCmdIndex;
        if (TryGetDraw(drawIndex, out var draw))
        {
            return (draw, drawIndex);
        }
        return (default, -1);
    }

    public void Barrier(ICommandBuffer cmdBuf, BarrierPreset preset, bool force)
    {
        if (Count > 0 && _buffer is not null)
        {
            cmdBuf.Barrier(_buffer.Buffer, preset, force);
        }
    }

    #endregion

    #region Lifecycle

    protected override ResultCode OnInitializing()
    {
        _logger.LogInformation("Initializing.");
        _buffer = new RingElementBuffer<DRAW_TYPE>(
            Context,
            (int)GraphicsSettings.MaxFrameInFlight,
            _initialCapacity,
            BufferUsageBits.Storage | BufferUsageBits.Indirect,
            hostVisible: true,
            debugName: $"{StreamType}_{StreamName}"
        );
        if (IsInstancing)
        {
            _instChangeSub = _resourceManager?.InstancingManager.Events.Subscribe<InstancingUpdatedEvent>(OnInstancingUpdated);
        }
        _needsRebuild = true;
        return ResultCode.Ok;
    }

    protected override ResultCode OnTearingDown()
    {
        _logger.LogInformation("Tearing down.");
        _instChangeSub?.Dispose();
        Disposer.DisposeAndRemove(ref _buffer);
        _drawsByMaterial.Clear();
        _materialRanges.Clear();
        _pendingUpdates.Clear();
        _materialTypes.Clear();
        _drawVersions.Clear();
        _changedGeometries.Clear();
        _entitiesByGeometry.Clear();
        _geometryByEntity.Clear();
        Count = 0;
        return ResultCode.Ok;
    }

    #endregion

    #region Update

    public bool Update()
    {
        // Not an event: those arrive in the next frame, when the draws have already used the new buffers
        var elementCountVersion = _resourceManager?.Geometries.ElementCountVersion ?? 0;
        if (elementCountVersion != _elementCountVersion)
        {
            QueueElementCountChanges(_elementCountVersion);
            _elementCountVersion = elementCountVersion;
        }

        if (_lastDataChangeTicks <= _lastBufferUploadTicks && !_needsRebuild)
        {
            return true;
        }

        if (_needsRebuild)
        {
            // Taken before the data is read: any thread may dispatch the events during the rebuild, and a
            // request made then needs another one.
            _needsRebuild = false;
            Interlocked.MemoryBarrier();
            _pendingUpdates.Clear();
            var rebuilt = false;
            try
            {
                rebuilt = Rebuild();
            }
            finally
            {
                if (!rebuilt)
                {
                    _needsRebuild = true;
                }
            }
            return rebuilt;
        }

        return ApplyIncrementalUpdates();
    }

    /// <summary>
    /// Full rebuild: re-collects all entities matching this stream, sorts by material,
    /// uploads to GPU. O(N) where N = entity count in this stream.
    /// </summary>
    private bool Rebuild()
    {
        using var t = _tracer.BeginScope($"Rebuild");

        // Clear previous state
        foreach (var list in _drawsByMaterial.Values.AsValueEnumerable())
            list.Clear();
        _materialRanges.Clear();
        _materialTypes.Clear();
        Count = 0;

        // Read before the data, like the rebuild flag
        var dataChangeTicks = _lastDataChangeTicks;
        if (_entities is null || _entities.Count == 0)
        {
            _lastBufferUploadTicks = dataChangeTicks;
            return true;
        }

        // Collect draws for entities that match this stream's post-filters
        foreach (var entity in _entities.AsValueEnumerable())
        {
            if (!entity.Valid)
            {
                continue;
            }
            // An entity without a draw must not keep the index of its former one, which is now another's
            _renderables[entity].DrawCmdIndex = -1;
            ref var comp = ref _components[entity];
            if (!HasElements(ref comp))
                continue;

            var draw = CreateDrawInfo(entity);
            if (GetEntityId(ref draw) == 0)
                continue;

            var matType = GetCurrentMaterialTypeId(ref draw);
            if (!_drawsByMaterial.TryGetValue(matType, out var list))
            {
                list = new FastList<DRAW_TYPE>(_initialCapacity);
                _drawsByMaterial[matType] = list;
            }
            list.Add(draw);
            Count++;
        }

        foreach (var kvp in _drawsByMaterial.AsValueEnumerable())
        {
            if (kvp.Value.Count > 0)
                _materialTypes.Add(kvp.Key);
        }

        // Sort each material group by MeshId for better GPU cache coherence
        SortByMeshId();

        // Compute material ranges and write DrawCmdIndex/DrawCategory back to entities
        ComputeRangesAndWriteBack();

        _rebuildVersion = ++_version;
        _drawVersions.Clear();
        for (var i = 0; i < Count; ++i)
        {
            _drawVersions.Add(_rebuildVersion);
        }

        // Upload to GPU
        UploadToGpu();

        _lastBufferUploadTicks = dataChangeTicks;
        return true;
    }

    /// <summary>
    /// Incremental update: only re-uploads draws whose entity data changed (e.g., transform update
    /// causing NodeInfoIndex change). Does NOT handle structural changes (add/remove/material change).
    /// </summary>
    private bool ApplyIncrementalUpdates()
    {
        if (_pendingUpdates.Count == 0)
        {
            _lastBufferUploadTicks = _lastDataChangeTicks;
            return true;
        }

        using var t = _tracer.BeginScope("IncrementalUpdate");

        // The draws are patched into a fresh ring slot, never the one submits in flight may still
        // read (issue #176): record what changed, then upload it after advancing the ring.
        var version = _version + 1;
        var changed = false;
        foreach (var entity in _pendingUpdates.AsValueEnumerable())
        {
            ref var renderable = ref _renderables[entity];

            // Only process if this entity belongs to this stream
            if (
                renderable.DrawType != (int)StreamType
                || renderable.DrawVariants != (uint)Variants
                || renderable.DrawCmdIndex < 0
            )
                continue;

            var newDraw = CreateDrawInfo(entity);
            var drawIndex = renderable.DrawCmdIndex;
            var newMatType = GetCurrentMaterialTypeId(ref newDraw);
            // Find the material list and local index
            if (_materialRanges.TryGetValue(newMatType, out var range))
            {
                var localIndex = drawIndex - (int)range.Start;
                var list = _drawsByMaterial[newMatType];
                if (localIndex >= 0 && localIndex < list.Count)
                {
                    list[localIndex] = newDraw;
                    _drawVersions[drawIndex] = version;
                    changed = true;
                }
            }
        }

        if (changed)
        {
            _version = version;
            UploadToGpu();
        }

        _pendingUpdates.Clear();
        _lastBufferUploadTicks = _lastDataChangeTicks;
        return true;
    }

    /// <summary>
    /// Queues the draws whose geometry has another number of elements on the GPU than when they were created,
    /// or was removed from its manager.
    /// </summary>
    /// <param name="sinceVersion">The version up to which the draws are up to date.</param>
    private void QueueElementCountChanges(ulong sinceVersion)
    {
        if (_needsRebuild || _entities.Count == 0)
        {
            return;
        }
        try
        {
            var complete = _resourceManager!.Geometries.TryGetElementCountChanges(sinceVersion, _changedGeometries);
            if (complete && TracksGeometries)
            {
                foreach (var geometry in _changedGeometries)
                {
                    if (
                        _entitiesByGeometry.TryGetValue(geometry, out var entities)
                        && !QueueElementCountChanges(entities)
                    )
                    {
                        return;
                    }
                }
                return;
            }
            // Dynamic geometries change often, but a stream that does not track its geometries has none
            if (!complete || _changedGeometries.Exists(static geometry => !geometry.IsDynamic))
            {
                QueueElementCountChanges(_entities);
            }
        }
        finally
        {
            _changedGeometries.Clear();
        }
    }

    /// <returns><see langword="false"/> if the stream has to be rebuilt.</returns>
    private bool QueueElementCountChanges(HashSet<Entity> entities)
    {
        foreach (var entity in entities)
        {
            if (!entity.Valid)
            {
                continue;
            }
            ref var comp = ref _components[entity];
            var hasDraw = TryGetOwnDraw(entity, out var draw);
            if (
                HasElements(ref comp) != hasDraw // For example the first or the last point of a cloud
                || (hasDraw && GetMeshId(ref draw) != GetGeometry(ref comp)!.Id) // Removed and added again
            )
            {
                MarkRebuildNeeded();
                return false;
            }
            if (hasDraw && GetElementCount(ref draw) != GetElementCount(ref comp))
            {
                _pendingUpdates.Add(entity);
                _lastDataChangeTicks = Stopwatch.GetTimestamp();
            }
        }
        return true;
    }

    private bool HasElements(ref COMP_TYPE comp)
    {
        return IsValid(ref comp) && GetElementCount(ref comp) > 0;
    }

    private bool TryGetOwnDraw(Entity entity, out DRAW_TYPE draw)
    {
        return TryGetDraw(_renderables[entity].DrawCmdIndex, out draw) && GetEntityId(ref draw) == (uint)entity.Id;
    }

    private void TrackGeometry(Entity entity, Geometry? geometry)
    {
        if (!TracksGeometries)
        {
            return;
        }
        if (_geometryByEntity.TryGetValue(entity, out var previous))
        {
            if (ReferenceEquals(previous, geometry))
            {
                return;
            }
            _geometryByEntity.Remove(entity);
            var others = _entitiesByGeometry[previous];
            others.Remove(entity);
            if (others.Count == 0)
            {
                _entitiesByGeometry.Remove(previous);
            }
        }
        if (geometry is null)
        {
            return;
        }
        _geometryByEntity.Add(entity, geometry);
        if (!_entitiesByGeometry.TryGetValue(geometry, out var entities))
        {
            entities = [];
            _entitiesByGeometry.Add(geometry, entities);
        }
        entities.Add(entity);
    }

    /// <summary>
    /// Handles instancing update events and marks rebuild when the change type is Updated.
    /// </summary>
    /// <param name="e">The instancing update event arguments.</param>
    private void OnInstancingUpdated(InstancingUpdatedEvent e)
    {
        if (e.ChangeType == InstancingChangeOp.Updated && e.Instancing.IsDynamic == IsDynamic)
        {
            MarkRebuildNeeded();
        }
    }
    #endregion

    #region GPU Upload

    /// <summary>
    /// Sorts each material group by MeshId for better GPU cache coherence during rendering.
    /// Uses parallel sort for large lists.
    /// </summary>
    protected abstract void SortByMeshId();

    /// <summary>
    /// Computes contiguous material ranges and writes DrawCmdIndex/DrawCategory
    /// back to each entity's <see cref="Renderable"/> component for O(1) lookup.
    /// </summary>
    private void ComputeRangesAndWriteBack()
    {
        var offset = 0u;
        foreach (var (matId, list) in _drawsByMaterial.AsValueEnumerable())
        {
            if (list.Count == 0)
                continue;

            var range = new DrawRange(offset, (uint)list.Count);
            _materialRanges[matId] = range;

            // Write back DrawCmdIndex and DrawCategory to each entity's Renderable
            for (var i = 0; i < list.Count; i++)
            {
                var entityId = (int)GetEntityId(ref list.At(i));
                var entity = World.GetEntity(entityId);
                ref var renderable = ref _renderables[entity];
                renderable.DrawCmdIndex = (int)(offset + (uint)i);
            }

            offset += (uint)list.Count;
        }
    }

    /// <summary>
    /// Advances the ring buffer, then brings the new slot up to date: uploads all draw commands
    /// contiguously, sorted by material, if the slot predates the last rebuild (or is fresh), or else
    /// only the draws changed since the slot was last written.
    /// </summary>
    private void UploadToGpu()
    {
        if (_buffer is null || Count == 0)
            return;

        _buffer.Advance();
        if (_buffer.CurrentVersion < _rebuildVersion)
        {
            _buffer.EnsureCapacity((int)Count);
            var byteOffset = 0;
            foreach (var (_, list) in _drawsByMaterial)
            {
                if (list.Count > 0)
                {
                    _buffer.Upload(list, byteOffset);
                    byteOffset += list.Count * (int)GetDrawCommandSize();
                }
            }
        }
        else
        {
            var slotVersion = _buffer.CurrentVersion;
            foreach (var (matId, range) in _materialRanges.AsValueEnumerable())
            {
                var list = _drawsByMaterial[matId];
                for (var i = 0; i < list.Count; ++i)
                {
                    var drawIndex = (int)range.Start + i;
                    if (_drawVersions[drawIndex] > slotVersion)
                    {
                        _buffer.WriteElement(ref list.At(i), drawIndex);
                    }
                }
            }
        }
        _buffer.CurrentVersion = _version;
    }

    #endregion

    #region MeshDraw Construction

    protected abstract DRAW_TYPE CreateDrawInfo(Entity entity);

    #endregion

    #region ECS Event Handlers

    public void EntityAdded(Entity entity)
    {
        var (type, variants) = GetVariantsFromEntity(entity);
        Debug.Assert(variants.HasAllFlags(Variants));
        _entities.Add(entity);
        _renderables[entity].DrawVariants = (uint)Variants; // Pre-set category for O(1) checks during updates
        _renderables[entity].DrawType = (int)StreamType;
        TrackGeometry(entity, GetGeometry(ref _components[entity]));
        MarkRebuildNeeded();
    }

    public void EntityRemoved(Entity entity)
    {
        Debug.Assert(_entities.Contains(entity));
        _entities.Remove(entity);
        TrackGeometry(entity, null);
        _renderables[entity].DrawVariants = 0; // Clear category to indicate it's no longer in any stream
        _renderables[entity].DrawType = (int)DrawStreamType.None;
        MarkRebuildNeeded();
    }

    private (DrawStreamType, DrawStreamVariants) GetVariantsFromEntity(Entity entity)
    {
        ref var comp = ref _components[entity];
        var category = GetVariant(ref comp);
        var type = DrawStreamType.Opaque;
        if (entity.Has<TransparentComponent>())
        {
            type = DrawStreamType.Transparent;
        }
        else if (entity.Has<AlphaMaskComponent>())
        {
            type = DrawStreamType.AlphaMask;
        }
        return (type, category);
    }

    public void EntityChanged(Entity entity, in EntityChangedEvent e)
    {
        if (!_entities.Contains(entity))
            return;
        ref var meshComp = ref _components[entity];
        TrackGeometry(entity, GetGeometry(ref meshComp));
        if (_needsRebuild)
            return;

        ref var renderable = ref _renderables[entity];

        // If material or category changed, we need a full rebuild (structural change)
        if (renderable.DrawVariants != (uint)Variants || renderable.DrawType != (int)StreamType)
        {
            MarkRebuildNeeded();
            return;
        }
        var hasDraw = TryGetOwnDraw(entity, out var drawCmd);
        if (hasDraw != HasElements(ref meshComp))
        {
            MarkRebuildNeeded();
            return;
        }
        if (!hasDraw)
        {
            return; // Nothing to draw, before and now
        }
        if (GetActualMaterialTypeId(ref meshComp) != GetCurrentMaterialTypeId(ref drawCmd))
        {
            MarkRebuildNeeded();
            return;
        }

        // Otherwise, queue an incremental update (e.g., transform changed → NodeInfoIndex)
        _pendingUpdates.Add(e.Entity);
        _lastDataChangeTicks = Stopwatch.GetTimestamp();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void MarkRebuildNeeded()
    {
        _needsRebuild = true;
        _lastDataChangeTicks = Stopwatch.GetTimestamp();
    }

    #endregion

    public bool Has(Entity entity)
    {
        return _entities.Contains(entity);
    }

    protected abstract bool IsValid(ref COMP_TYPE comp);

    /// <summary>
    /// Gets whether the stream remembers which entities use a geometry. Only worth its memory if the
    /// geometries can change their number of elements.
    /// </summary>
    protected virtual bool TracksGeometries => true;

    protected abstract Geometry? GetGeometry(ref COMP_TYPE comp);

    /// <summary>
    /// Gets how many elements (indices, lines or points) the draw has.
    /// </summary>
    protected abstract uint GetElementCount(ref DRAW_TYPE draw);

    /// <summary>
    /// Gets how many elements of a valid component can be drawn now. Must only count what is uploaded, since
    /// the draw would read past the end of the buffers otherwise. Nothing is drawn if it is 0.
    /// </summary>
    protected abstract uint GetElementCount(ref COMP_TYPE comp);

    protected abstract uint GetCurrentMaterialTypeId(ref DRAW_TYPE draw);

    protected abstract uint GetActualMaterialTypeId(ref COMP_TYPE comp);

    protected abstract uint GetMeshId(ref DRAW_TYPE draw);

    protected abstract uint GetEntityId(ref DRAW_TYPE draw);

    protected abstract DrawStreamVariants GetVariant(ref COMP_TYPE comp);

    protected abstract uint GetDrawCommandSize();
}
