using HelixToolkit.Nex.Shaders;

namespace HelixToolkit.Nex.Geometries;

/// <summary>
/// Manages a pool of geometry resources with automatic ID assignment and lifecycle management.
/// </summary>
/// <remarks>
/// The geometry pool provides:
/// <list type="bullet">
/// <item>Automatic ID generation and recycling using a free-list algorithm</item>
/// <item>Generation numbers to prevent the ABA problem</item>
/// <item>Automatic disposal of geometry GPU buffers when destroyed</item>
/// <item>Thread-safe operations</item>
/// </list>
/// Every operation can be called from any thread, for example while a background import adds
/// geometries. The exceptions are <see cref="Objects"/> and <see cref="GetEnumerator"/>: they are live
/// views of the pool and may miss, or already include, geometries another thread is adding or removing.
/// </remarks>
/// <param name="context">The graphics context used to create and fill the buffers.</param>
/// <param name="events">The channel for the events of the manager, or <see langword="null"/> to create one.</param>
public sealed class GeometryManager(IContext context, EventChannel? events = null) : IGeometryManager
{
    private static readonly ILogger _logger = LogManager.Create<GeometryManager>();
    private readonly IContext _context = context;
    private readonly Pool<GeometryResourceType, Geometry> _pool = new();
    private readonly Dictionary<Geometry, int> _indexCountDict = []; // Tracks index counts for static geometries to manage TotalStaticIndexCount
    private readonly object _lock = new();

    // Geometries queued for deferred removal. Enqueued by RemoveDeferred (e.g. from Geometry.Dispose)
    // and actually removed by ProcessPendingRemovals, which the render loop calls once per frame
    // before the shared static-index buffer is rebuilt. This keeps the removal — and the resulting
    // static-mesh index reindex — at a single controlled frame boundary instead of mid-frame.
    private readonly List<Geometry> _pendingRemovals = [];

    /// <inheritdoc/>
    public EventChannel Events { get; } = events ?? EventBus.CreateChannel(nameof(GeometryManager));

    /// <summary>
    /// Gets the current number of active geometries in the pool.
    /// </summary>
    public int Count => _pool.Count;

    public int LastIndex => _pool.LastObjectIndex;

    public IReadOnlyList<Pool<GeometryResourceType, Geometry>.PoolEntry> Objects => _pool.Objects;

    /// <inheritdoc/>
    public int TotalStaticIndexCount { get; private set; } = 0;

    // The last geometries whose element count changed. Weak, so that the log keeps no geometry alive.
    // Has its own lock, which is taken while the locks of the manager or a geometry are held.
    private const int ChangeLogSize = 1024;
    private readonly WeakReference<Geometry>?[] _changeLog = new WeakReference<Geometry>?[ChangeLogSize];
    private readonly object _changeLogLock = new();
    private ulong _elementCountVersion;
    private ulong _contentVersion;

    /// <inheritdoc/>
    public ulong ElementCountVersion => Volatile.Read(ref _elementCountVersion);

    /// <inheritdoc/>
    public ulong ContentVersion => Volatile.Read(ref _contentVersion);

    /// <inheritdoc/>
    public bool TryGetElementCountChanges(ulong version, ICollection<Geometry> changed)
    {
        lock (_changeLogLock)
        {
            if (version > _elementCountVersion || _elementCountVersion - version > ChangeLogSize)
            {
                return false;
            }
            for (var i = version; i < _elementCountVersion; ++i)
            {
                if (_changeLog[i % ChangeLogSize]!.TryGetTarget(out var geometry))
                {
                    changed.Add(geometry);
                }
            }
            return true;
        }
    }

    internal void NotifyElementCountChanged(Geometry geometry)
    {
        lock (_changeLogLock)
        {
            _changeLog[_elementCountVersion % ChangeLogSize] = geometry.WeakSelf;
            Volatile.Write(ref _elementCountVersion, _elementCountVersion + 1);
        }
    }

    internal void PublishChange(uint geometryId, GeometryChangeOp operation)
    {
        Interlocked.Increment(ref _contentVersion);
        Events.PublishAsync(new GeometryUpdatedEvent(geometryId, operation));
    }

    /// <inheritdoc/>
    public async Task<(bool Success, Handle<GeometryResourceType>)> AddAsync(Geometry geometry)
    {
        Handle<GeometryResourceType> handle;
        Task<ResultCode> uploads;
        lock (_lock)
        {
            if (_disposed)
            {
                _logger.LogWarning("Geometry was added to a disposed GeometryManager.");
                return (false, Handle<GeometryResourceType>.Null);
            }
            if (geometry.Handle.Valid || geometry.Manager is not null)
            {
                if (geometry.Manager == this)
                {
                    return (true, geometry.Handle);
                }
                _logger.LogError("Geometry already belongs to a GeometryManager.");
                return (false, Handle<GeometryResourceType>.Null);
            }

            handle = _pool.Create(geometry);
            if (!handle.Valid)
                return (false, Handle<GeometryResourceType>.Null);

            geometry.Handle = handle;
            geometry.Manager = this;
            geometry.PropertyChanged += Geometry_PropertyChanged;
            geometry.UpdateBounds();

            if (!geometry.IsDynamic)
            {
                TotalStaticIndexCount += (int)geometry.IndexCount;
                _indexCountDict[geometry] = (int)geometry.IndexCount;
            }

            try
            {
                // Schedule GPU transfers inside the lock (fast: only enqueues work, no blocking I/O).
                var scheduled = geometry.ScheduleBufferUploadsInternal(
                    _context,
                    geometry.BufferDirty
                );
                // Started inside the lock, so that the render loop cannot finish the uploads unnoticed.
                uploads =
                    scheduled == ResultCode.Ok
                        ? geometry.WaitForPendingUploadsAsync()
                        : Task.FromResult(scheduled);
            }
            catch
            {
                Remove(geometry);
                throw;
            }
        }

        // Await GPU completion outside the lock so other threads aren’t blocked.
        var uploadResult = await uploads;
        lock (_lock)
        {
            if (geometry.Manager != this || geometry.Handle != handle)
            {
                _logger.LogWarning("Geometry was removed while its buffers were being uploaded.");
                return (false, Handle<GeometryResourceType>.Null);
            }
            if (uploadResult != ResultCode.Ok)
            {
                _logger.LogError("Failed to upload the buffers of a geometry: {RESULT}", uploadResult);
                Remove(geometry);
                return (false, Handle<GeometryResourceType>.Null);
            }
            PublishChange(handle.Index, GeometryChangeOp.Added);
        }
        return (true, handle);
    }

    /// <inheritdoc/>
    public Handle<GeometryResourceType> Add(Geometry geometry)
    {
        lock (_lock)
        {
            if (_disposed)
            {
                _logger.LogWarning("Geometry was added to a disposed GeometryManager.");
                return Handle<GeometryResourceType>.Null;
            }
            if (geometry.Handle.Valid || geometry.Manager is not null)
            {
                if (geometry.Manager == this)
                {
                    return geometry.Handle;
                }
                _logger.LogError("Geometry already belongs to a different GeometryManager.");
                return Handle<GeometryResourceType>.Null;
            }

            var handle = _pool.Create(geometry);
            if (handle.Valid)
            {
                geometry.Handle = handle;
                geometry.Manager = this;
                geometry.PropertyChanged += Geometry_PropertyChanged;
                ResultCode uploadResult;
                try
                {
                    uploadResult = geometry.UpdateBuffers(_context);
                }
                catch
                {
                    Remove(geometry);
                    throw;
                }
                geometry.UpdateBounds();
                if (!geometry.IsDynamic)
                {
                    TotalStaticIndexCount += (int)geometry.IndexCount;
                    _indexCountDict[geometry] = (int)geometry.IndexCount;
                }
                if (uploadResult != ResultCode.Ok)
                {
                    _logger.LogError("Failed to upload the buffers of a geometry: {RESULT}", uploadResult);
                    Remove(geometry);
                    return Handle<GeometryResourceType>.Null;
                }
                PublishChange(geometry.Id, GeometryChangeOp.Added);
            }
            return geometry.Handle;
        }
    }

    /// <inheritdoc/>
    public bool TryAdd(Geometry geometry, out Handle<GeometryResourceType> handle)
    {
        handle = Add(geometry);
        return handle.Valid;
    }

    /// <inheritdoc/>
    public Geometry? GetGeometryById(uint index)
    {
        // Deliberately lock-free: this is called while command buffers are being recorded, and an Add on
        // another thread holds _lock while it waits for the context's submit lock. The pool never
        // shrinks its storage, so a racing read sees either the geometry or null.
        if (_pool.Objects.Count <= index)
        {
            return null;
        }
        return _pool.Objects[(int)index].Obj;
    }

    /// <inheritdoc/>
    public Geometry? GetGeometry(Handle<GeometryResourceType> handle)
    {
        return _pool.Get(handle);
    }

    private void Geometry_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is Geometry geometry)
        {
            // Handle property changes if needed, e.g., mark geometry as dirty for rendering
            _logger.LogDebug("Geometry property changed: {PropertyName}", e.PropertyName);
            PublishChange(geometry.Id, GeometryChangeOp.Updated);
        }
    }

    /// <inheritdoc/>
    public ResultCode UploadStaticMeshIndices(ElementBuffer<uint> buffer)
    {
        // One lock over sizing and writing, so a concurrent add or remove cannot make them disagree.
        lock (_lock)
        {
            var totalCount = 0;
            foreach (var geometry in _pool.Where(g => !g.IsDynamic))
            {
                totalCount += (int)geometry.IndexCount;
            }
            var written = true;
            var result = buffer.WriteDynamic(
                totalCount,
                ctx => written = UploadStaticMeshIndices(ref ctx)
            );
            return result == ResultCode.Ok && !written ? ResultCode.RuntimeError : result;
        }
    }

    /// <inheritdoc/>
    public void UpdateDirtyBuffers(IContext context)
    {
        // Holding the lock keeps geometries that another thread is adding or removing out of sight
        // until their buffer uploads are scheduled, respectively their buffers are released.
        lock (_lock)
        {
            foreach (var geometry in _pool)
            {
                geometry.TryCompletePendingBufferUpdate();
                // An upload still in flight could overwrite newer data written now, so changes made
                // meanwhile stay dirty until it has completed.
                if (
                    geometry.BufferDirty != GeometryBufferType.None
                    && !geometry.HasPendingBufferUpdate
                )
                {
                    geometry.UpdateBuffers(context);
                }
            }
        }
    }

    /// <inheritdoc/>
    public bool UploadStaticMeshIndices(ref SafeWriteContext ctx)
    {
        lock (_lock)
        {
            uint currentOffset = 0;
            foreach (var entry in _pool.Objects)
            {
                var geometry = entry.Obj;
                if (geometry is not null && !geometry.IsDynamic)
                {
                    var result = ctx.Write(geometry.Indices);
                    if (result != ResultCode.Ok)
                    {
                        _logger.LogError(
                            "Failed to write indices for geometry ID {GeometryId}: {ResultCode}",
                            geometry.Id,
                            result
                        );
                        return false;
                    }
                    geometry.IndexOffset = currentOffset;
                    currentOffset += geometry.IndexCount;
                }
            }
            return true;
        }
    }

    /// <inheritdoc/>
    public void Clear()
    {
        lock (_lock)
        {
            // Discard any deferred removals; the geometries are still pooled and will be removed
            // by the snapshot loop below.
            _pendingRemovals.Clear();

            // Take a snapshot of all geometries currently in the pool (static and dynamic).
            var list = _pool
                .Objects.Select(entry => entry.Obj)
                .Where(geometry => geometry is not null)
                .ToList();
            foreach (var geometry in list)
            {
                Remove(geometry!);
            }
            Debug.Assert(_pool.Count == 0, "Pool should be empty after Clear.");
            Debug.Assert(
                TotalStaticIndexCount == 0,
                "TotalStaticIndexCount should be zero after Clear."
            );
            Debug.Assert(
                _indexCountDict.Count == 0,
                "_indexCountDict should be empty after Clear."
            );
        }
    }

    public ResultCode UploadMeshInfoDynamic(ElementBuffer<MeshInfo> buffer)
    {
        lock (_lock)
        {
            return buffer.WriteDynamic(
                _pool.LastObjectIndex + 1,
                _pool,
                static (ctx, pool) =>
                {
                    var empty = new MeshInfo
                    {
                        BoxMax = Vector3.Zero,
                        BoxMin = Vector3.Zero,
                        SphereCenter = Vector3.Zero,
                        SphereRadius = 0,
                        IndexBufferAddress = 0,
                        VertexBufferAddress = 0,
                        VertexColorBufferAddress = 0,
                        VertexPropsBufferAddress = 0,
                    };
                    for (var i = 0; i <= pool.LastObjectIndex; ++i)
                    {
                        if (pool.Objects[i].Obj is null)
                        {
                            ctx.Write(ref empty);
                            continue;
                        }
                        var geo = pool.Objects[i].Obj!;
                        var meshInfo = new MeshInfo
                        {
                            BoxMax = geo.BoundingBoxLocal.Maximum,
                            BoxMin = geo.BoundingBoxLocal.Minimum,
                            SphereCenter = geo.BoundingSphereLocal.Center,
                            SphereRadius = geo.BoundingSphereLocal.Radius,
                            IndexBufferAddress = geo.IndexBuffer.GpuAddress,
                            VertexBufferAddress = geo.VertexBuffer.GpuAddress,
                            VertexColorBufferAddress = geo.VertexColorAddress,
                            VertexPropsBufferAddress = geo.VertexPropsAddress,
                        };
                        ctx.Write(ref meshInfo);
                    }
                }
            );
        }
    }

    public Pool<GeometryResourceType, Geometry>.Enumerator GetEnumerator()
    {
        return _pool.GetEnumerator();
    }

    /// <inheritdoc/>
    public bool Remove(Geometry geometry)
    {
        lock (_lock)
        {
            // geometry.Manager may already be null if Remove is called from Geometry.Dispose
            // (which nulls Manager first to prevent re-entrant disposal loops).
            if (geometry.Manager != this || !geometry.Handle.Valid)
            {
                _logger.LogError("Geometry does not belong to this GeometryManager.");
                return false;
            }
            var handle = geometry.Handle;
            var id = geometry.Id; // save before clearing the handle
            geometry.PropertyChanged -= Geometry_PropertyChanged;
            geometry.Release();
            _pool.Destroy(handle);
            if (_indexCountDict.ContainsKey(geometry))
            {
                TotalStaticIndexCount -= _indexCountDict[geometry];
                _indexCountDict.Remove(geometry);
            }
            PublishChange(id, GeometryChangeOp.Removed);
            return true;
        }
    }

    /// <inheritdoc/>
    public void RemoveDeferred(Geometry geometry)
    {
        // geometry.Manager may already be null if called from Geometry.Dispose after the manager
        // reference was cleared; in that case there is nothing pooled to defer.
        if (geometry.Manager != this || !geometry.Handle.Valid)
        {
            _logger.LogError("Geometry does not belong to this GeometryManager.");
            return;
        }
        lock (_lock)
        {
            // The geometry stays live in the pool until ProcessPendingRemovals runs, so its indices
            // remain in the shared static-index buffer (harmless — it is no longer drawn) and other
            // geometries' offsets are not disturbed until the controlled removal point.
            if (!_pendingRemovals.Contains(geometry))
            {
                _pendingRemovals.Add(geometry);
            }
        }
    }

    /// <inheritdoc/>
    public void ProcessPendingRemovals()
    {
        Geometry[] toRemove;
        lock (_lock)
        {
            if (_pendingRemovals.Count == 0)
            {
                return;
            }
            toRemove = [.. _pendingRemovals];
            _pendingRemovals.Clear();
        }

        // Remove takes the lock per call; performing the removals here (typically at the top of the
        // render loop's resource update, before the static-index buffer is rebuilt) means the
        // index reindex happens once, at a GPU-safe point.
        foreach (var geometry in toRemove)
        {
            Remove(geometry);
        }
    }

    public int GetDirtyCount()
    {
        int count = 0;
        foreach (var geometry in this)
        {
            // Lock-free (see GetGeometryById): a geometry being removed right now can read as null.
            if (geometry is not null && geometry.BufferDirty != GeometryBufferType.None)
            {
                ++count;
            }
        }
        return count;
    }

    #region IDisposable Support
    private bool _disposed;

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }
            Clear();
            _disposed = true;
        }
    }
    #endregion
}
