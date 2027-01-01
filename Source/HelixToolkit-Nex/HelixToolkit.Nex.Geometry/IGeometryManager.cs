using HelixToolkit.Nex.Shaders;
namespace HelixToolkit.Nex.Geometries;

public enum GeometryChangeOp
{
    Added,
    Updated,
    Removed,
}

public readonly struct GeometryUpdatedEvent(uint geometryId, GeometryChangeOp changeType) : IEvent
{
    public readonly uint GeometryId { get; } = geometryId;
    public readonly GeometryChangeOp ChangeType { get; } = changeType;
}

/// <summary>
/// Defines the contract for a geometry pool that manages geometry resources with automatic ID assignment and lifecycle management.
/// </summary>
/// <remarks>
/// A manager belongs to one resource manager of the engine, since a geometry has only one
/// <see cref="Geometry.IndexOffset"/>. To share geometries, share the whole resource manager.
/// </remarks>
public interface IGeometryManager : IDisposable
{
    /// <summary>
    /// Gets the channel this manager publishes its events to. A manager that wraps another one must
    /// return the channel of the wrapped manager, otherwise the engine misses its changes.
    /// </summary>
    EventChannel Events { get; }

    /// <summary>
    /// Gets a read-only list of pool entries containing geometry resources.
    /// </summary>
    IReadOnlyList<Pool<GeometryResourceType, Geometry>.PoolEntry> Objects { get; }

    /// <summary>
    /// Gets the current number of active geometries in the pool.
    /// </summary>
    int Count { get; }

    /// <summary>
    /// Gets the total number of indices in static geometries.
    /// </summary>
    int TotalStaticIndexCount { get; }

    /// <summary>
    /// Gets a number that increases whenever a geometry changed: it was added or removed, it uses new buffers, or
    /// it has other bounds. Unlike a <see cref="GeometryUpdatedEvent"/> it is visible immediately. A manager that
    /// wraps another one must return the number of the wrapped manager.
    /// </summary>
    ulong ChangeVersion { get; }

    /// <summary>
    /// Gets a number that increases whenever <see cref="UploadStaticMeshIndices(ElementBuffer{uint})"/> has to be
    /// called, because a static geometry has new indices.
    /// </summary>
    ulong StaticIndexVersion { get; }

    /// <summary>
    /// Adds the geometries that increased <see cref="ChangeVersion"/> after the given version to a list. A
    /// geometry may be added more than once.
    /// </summary>
    /// <param name="version">A former value of <see cref="ChangeVersion"/>.</param>
    /// <param name="changed">The list to add to.</param>
    /// <returns>
    /// <see langword="false"/> if the changes are not known, for example because there were too many. The
    /// caller has to check every geometry then.
    /// </returns>
    bool TryGetChanges(ulong version, ICollection<Geometry> changed);

    /// <summary>
    /// Adds a new geometry to the Geometry Manager and uploads its buffers. The render loop uses them from the
    /// next frame on.
    /// </summary>
    /// <param name="geometry">The geometry to add.</param>
    /// <returns>Returns valid handle if success, otherwise failed.</returns>
    Handle<GeometryResourceType> Add(Geometry geometry);

    /// <summary>
    /// Adds the geometry to the pool, schedules GPU buffer uploads, and returns a <see cref="Task"/> that
    /// completes once all GPU transfers have finished. The render loop uses the buffers from the next frame on.
    /// </summary>
    /// <param name="geometry">The geometry to add. Must not already belong to a manager.</param>
    /// <returns>
    /// A <see cref="Task{T}"/> whose result is a <c>(bool Success, Handle<GeometryResourceType>)</c> tuple.
    /// <c>Success</c> is <see langword="false"/> if the geometry already belongs to another manager, was
    /// removed meanwhile, or its upload failed. After a failed upload the geometry does not belong to the
    /// manager and can be added again.
    /// </returns>
    Task<(bool Success, Handle<GeometryResourceType>)> AddAsync(Geometry geometry);

    /// <summary>
    /// Remove geometry from Geometry Manager. You can also call geometry.Dispose() to remove geometry from Geometry Manager.
    /// </summary>
    /// <remarks>
    /// Releases the buffers immediately, so do not call it while a viewport that draws the geometry is recorded. Use
    /// <see cref="RemoveDeferred"/> or <see cref="Geometry.Dispose()"/> on other threads.
    /// </remarks>
    /// <param name="geometry"></param>
    /// <returns>Whether geometry is removed successfully.</returns>
    bool Remove(Geometry geometry);

    /// <summary>
    /// Queues a geometry for deferred removal. The geometry stays live in the pool until
    /// <see cref="ProcessPendingRemovals"/> runs (typically once per frame on the render thread,
    /// before the shared static-mesh index buffer is rebuilt), so the removal and the resulting
    /// static-index reindex happen at a single GPU-safe frame boundary rather than mid-frame.
    /// </summary>
    /// <param name="geometry">The geometry to remove on the next <see cref="ProcessPendingRemovals"/>.</param>
    void RemoveDeferred(Geometry geometry);

    /// <summary>
    /// Performs all removals queued by <see cref="RemoveDeferred"/>. Intended to be called once per
    /// frame by the render loop, before the static-mesh index data is updated.
    /// </summary>
    void ProcessPendingRemovals();

    /// <summary>
    /// Uploads the index data for all static mesh geometries in the pool to the specified write context.
    /// </summary>
    /// <remarks>Only geometries that are not marked as dynamic are processed. If any write operation fails,
    /// the method logs an error and returns <see langword="false"/>. The method is thread-safe.</remarks>
    /// <param name="ctx">The write context used to transfer index data. Must be a valid and writable context.</param>
    /// <returns><see langword="true"/> if all static mesh indices are successfully uploaded; otherwise, <see langword="false"/>.</returns>
    bool UploadStaticMeshIndices(ref SafeWriteContext ctx);

    /// <summary>
    /// Packs the indices of all static geometries into <paramref name="buffer"/>, resizing it as needed,
    /// and assigns their <see cref="Geometry.IndexOffset"/>. Offsets assigned earlier may change.
    /// </summary>
    /// <param name="buffer">The host-visible shared index buffer.</param>
    /// <returns><see cref="ResultCode.Ok"/> when all indices were written.</returns>
    ResultCode UploadStaticMeshIndices(ElementBuffer<uint> buffer)
    {
        var written = true;
        var result = buffer.WriteDynamic(
            TotalStaticIndexCount,
            ctx => written = UploadStaticMeshIndices(ref ctx)
        );
        return result == ResultCode.Ok && !written ? ResultCode.RuntimeError : result;
    }

    /// <summary>
    /// Uploads the buffers of all geometries that changed, and starts to use the new buffers. Only the render loop
    /// calls it, before it records a viewport, so the geometries have the same buffers while a viewport is recorded.
    /// Only <see cref="Remove"/> does not wait for it.
    /// </summary>
    /// <param name="context">The graphics context used to create and fill the buffers.</param>
    void UpdateDirtyBuffers(IContext context);

    /// <summary>
    /// Clears all geometries from the pool and disposes their resources.
    /// </summary>
    void Clear();

    /// <summary>
    /// Get geometry by its index. Note that the geometry may be null if it has been removed from the pool, so always check for null before using the returned geometry.
    /// </summary>
    /// <param name="index"></param>
    /// <returns></returns>
    Geometry? GetGeometryById(uint index);

    /// <summary>
    /// Get geometry by its handle. Note that the geometry may be null if it has been removed from the pool, so always check for null before using the returned geometry.
    /// </summary>
    /// <param name="handle"></param>
    /// <returns></returns>
    Geometry? GetGeometry(Handle<GeometryResourceType> handle);

    /// <summary>
    /// Gets an enumerator that iterates through all active geometries in the pool.
    /// This is more efficient than using GetAll() as it avoids heap allocations and allows for direct access to the underlying geometry objects.
    /// </summary>
    /// <returns></returns>
    Pool<GeometryResourceType, Geometry>.Enumerator GetEnumerator();

    /// <summary>
    /// Gets the number of geometries that needs to update their GPU buffers. 
    /// </summary>
    /// <returns>The number of geometries marked as dirty.</returns>
    int GetDirtyCount();
    /// <summary>
    /// Uploads the mesh information of all geometries to the GPU. 
    /// The method returns a <see cref="ResultCode"/> indicating the success or failure of the upload operation.
    /// </summary>
    /// <param name="buffer"></param>
    /// <returns></returns>
    ResultCode UploadMeshInfoDynamic(ElementBuffer<MeshInfo> buffer);
}
