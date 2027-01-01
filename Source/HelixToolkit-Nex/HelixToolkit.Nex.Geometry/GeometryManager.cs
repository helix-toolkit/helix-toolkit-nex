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
/// geometries. The exceptions are:
/// <list type="bullet">
/// <item><see cref="Objects"/> and <see cref="GetEnumerator"/> are live views of the pool and may miss, or already
/// include, geometries another thread is adding or removing.</item>
/// <item><see cref="Remove"/>, <see cref="Clear"/> and <see cref="Dispose"/> release the buffers immediately. Do not
/// call them while a viewport that draws the geometry is recorded. Use <see cref="RemoveDeferred"/> or
/// <see cref="Geometry.Dispose()"/> on other threads.</item>
/// </list>
/// </remarks>
/// <param name="context">The graphics context used to create and fill the buffers.</param>
/// <param name="events">The channel for the events of the manager, or <see langword="null"/> to create one.</param>
public sealed class GeometryManager(IContext context, EventChannel? events = null) : IGeometryManager
{
    private static readonly ILogger _logger = LogManager.Create<GeometryManager>();
    private readonly IContext _context = context;
    private readonly Pool<GeometryResourceType, Geometry> _pool = new();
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
    public int TotalStaticIndexCount
    {
        get
        {
            lock (_lock)
            {
                var count = 0;
                foreach (var geometry in _pool)
                {
                    count += geometry.IsDynamic ? 0 : (int)geometry.IndexCount;
                }
                return count;
            }
        }
    }

    // The last geometries that have changed. Weak, so that the log keeps no geometry alive. Has its own lock,
    // since a geometry may change while another thread holds the lock of the manager.
    private const int ChangeLogSize = 4096;
    private readonly WeakReference<Geometry>?[] _changeLog = new WeakReference<Geometry>?[ChangeLogSize];
    private readonly object _changeLogLock = new();
    private ulong _changeVersion;

    // Whether a geometry may have something to upload or to commit, so that a frame without changes does not have
    // to look at every geometry
    private int _updateRequested;

    /// <inheritdoc/>
    public ulong ChangeVersion => Volatile.Read(ref _changeVersion);

    /// <inheritdoc/>
    public ulong StaticIndexVersion { get; private set; }

    /// <inheritdoc/>
    public bool TryGetChanges(ulong version, ICollection<Geometry> changed)
    {
        lock (_changeLogLock)
        {
            if (version > _changeVersion || _changeVersion - version > ChangeLogSize)
            {
                return false;
            }
            for (var i = version; i < _changeVersion; ++i)
            {
                if (_changeLog[i % ChangeLogSize]!.TryGetTarget(out var geometry))
                {
                    changed.Add(geometry);
                }
            }
            return true;
        }
    }

    /// <summary>
    /// Makes the render loop look for geometries with new data. Call it after the geometry was marked.
    /// </summary>
    internal void RequestUpdate()
    {
        Volatile.Write(ref _updateRequested, 1);
    }

    /// <summary>
    /// Tells the engine and the subscribers of <see cref="Events"/> that a geometry has changed.
    /// </summary>
    internal void NotifyChanged(Geometry geometry)
    {
        // A copy, since another thread may be removing the geometry
        var handle = geometry.Handle;
        if (handle.Valid)
        {
            NotifyChanged(geometry, handle.Index, GeometryChangeOp.Updated);
        }
    }

    private void NotifyChanged(Geometry geometry, uint id, GeometryChangeOp operation)
    {
        lock (_changeLogLock)
        {
            _changeLog[_changeVersion % ChangeLogSize] = geometry.WeakSelf;
            Volatile.Write(ref _changeVersion, _changeVersion + 1);
        }
        Events.PublishAsync(new GeometryUpdatedEvent(id, operation));
    }

    /// <summary>
    /// Static geometry may have uploaded everything before it was added, but the shared index buffer lacks its indices.
    /// </summary>
    private static void RequestSharedIndices(Geometry geometry)
    {
        if (!geometry.IsDynamic)
        {
            geometry.MarkDirty(GeometryBufferType.Index);
        }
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
            RequestSharedIndices(geometry);
            geometry.UpdateBounds();

            try
            {
                // Schedule GPU transfers inside the lock (fast: only enqueues work, no blocking I/O).
                uploads = geometry.UpdateBuffersAsync(_context);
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
            NotifyChanged(geometry, handle.Index, GeometryChangeOp.Added);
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
                RequestSharedIndices(geometry);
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
                if (uploadResult != ResultCode.Ok)
                {
                    _logger.LogError("Failed to upload the buffers of a geometry: {RESULT}", uploadResult);
                    Remove(geometry);
                    return Handle<GeometryResourceType>.Null;
                }
                NotifyChanged(geometry, handle.Index, GeometryChangeOp.Added);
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

    /// <inheritdoc/>
    public ResultCode UploadStaticMeshIndices(ElementBuffer<uint> buffer)
    {
        // One lock over sizing and writing, so a concurrent add or remove cannot make them disagree.
        lock (_lock)
        {
            var count = TotalStaticIndexCount;
            if (count == 0)
            {
                // Nothing to write, but geometries whose indices were removed must not draw the former ones
                foreach (var geometry in _pool)
                {
                    geometry.SetSharedIndices(0);
                }
                return ResultCode.Ok;
            }
            var written = true;
            var result = buffer.WriteDynamic(
                count,
                ctx => written = UploadStaticMeshIndices(ref ctx)
            );
            return result == ResultCode.Ok && !written ? ResultCode.RuntimeError : result;
        }
    }

    /// <inheritdoc/>
    public void UpdateDirtyBuffers(IContext context)
    {
        // Reset before looking, so that a change made meanwhile requests another update
        if (Interlocked.Exchange(ref _updateRequested, 0) == 0)
        {
            return;
        }
        // Holding the lock keeps geometries that another thread is adding or removing out of sight
        // until their buffer uploads are scheduled, respectively their buffers are released.
        lock (_lock)
        {
            foreach (var geometry in _pool)
            {
                var changed = geometry.UploadAndCommit(context);
                if (changed == GeometryBufferType.None)
                {
                    continue;
                }
                if (changed.HasAllFlags(GeometryBufferType.Index) && !geometry.IsDynamic)
                {
                    ++StaticIndexVersion;
                }
                NotifyChanged(geometry);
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
                    geometry.SetSharedIndices(currentOffset);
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
                    for (var i = 0; i <= pool.LastObjectIndex; ++i)
                    {
                        var meshInfo = pool.Objects[i].Obj?.GetMeshInfo() ?? default;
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
            _pendingRemovals.Remove(geometry); // Or it would be removed again after it was added again
            var handle = geometry.Handle;
            var id = geometry.Id; // save before clearing the handle
            geometry.Release();
            _pool.Destroy(handle);
            NotifyChanged(geometry, id, GeometryChangeOp.Removed);
            return true;
        }
    }

    /// <inheritdoc/>
    public void RemoveDeferred(Geometry geometry)
    {
        lock (_lock)
        {
            // geometry.Manager may already be null if called from Geometry.Dispose after the manager
            // reference was cleared; in that case there is nothing pooled to defer.
            if (geometry.Manager != this || !geometry.Handle.Valid)
            {
                _logger.LogError("Geometry does not belong to this GeometryManager.");
                return;
            }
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
