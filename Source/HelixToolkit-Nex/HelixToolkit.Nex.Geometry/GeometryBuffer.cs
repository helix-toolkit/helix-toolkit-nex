namespace HelixToolkit.Nex.Geometries;

/// <summary>
/// One GPU buffer of a geometry, for example its vertices. New data never goes to the buffer that is in use:
/// <see cref="GeometryBuffer{T}.Stage"/> uploads it to another one, and <see cref="Commit"/> swaps the two.
/// </summary>
/// <remarks>
/// Growing, failed and asynchronous uploads need no special cases that way, and the GPU never reads a buffer
/// that is being written. Not thread-safe, the geometry holds its lock.
/// </remarks>
internal abstract class GeometryBuffer
{
    /// <summary>
    /// Gets the buffer in use.
    /// </summary>
    public BufferResource Buffer { get; protected set; } = BufferResource.Null;

    /// <summary>
    /// Gets the number of elements in <see cref="Buffer"/>.
    /// </summary>
    public int Count { get; protected set; }

    /// <summary>
    /// Gets the number that was passed to <see cref="GeometryBuffer{T}.Stage"/> with the data in
    /// <see cref="Buffer"/>.
    /// </summary>
    public int Info { get; protected set; }

    /// <summary>
    /// Gets the asynchronous upload of the staged data, or <see langword="null"/> if it has none.
    /// </summary>
    public IAsyncUploadHandle? Upload { get; protected set; }

    public bool IsUploading => Upload is { IsCompleted: false };

    /// <summary>
    /// Starts to use the staged data, if there is any.
    /// </summary>
    /// <param name="timeline">
    /// Tells when the GPU has finished with the former buffer, so that it can be used again. It can only be used
    /// by the render thread. <see langword="null"/> to dispose the former buffer.
    /// </param>
    public abstract void Commit(SubmitTimeline? timeline);

    /// <summary>
    /// Finds the former buffers that the GPU has finished with. Only for the render thread.
    /// </summary>
    public abstract void Recycle(SubmitTimeline timeline);

    /// <summary>
    /// Drops the staged data.
    /// </summary>
    public abstract void Discard();

    /// <summary>
    /// Disposes all buffers.
    /// </summary>
    public abstract void Release();
}

/// <inheritdoc/>
internal sealed class GeometryBuffer<T> : GeometryBuffer
    where T : unmanaged
{
    private ElementBuffer<T>? _current;
    private ElementBuffer<T>? _staged;
    private bool _hasStaged;
    private int _stagedCount;
    private int _stagedInfo;

    // Former buffers of a dynamic geometry: those that the GPU may still read, oldest first, and a free one
    private Queue<(ElementBuffer<T> Buffer, ulong Serial)>? _retired;
    private ElementBuffer<T>? _free;

    /// <summary>
    /// Uploads data to a buffer that is not in use. Replaces data that was staged before.
    /// </summary>
    /// <param name="context">The context that creates the buffer.</param>
    /// <param name="data">The array with the data.</param>
    /// <param name="count">The number of elements. 0 to have no buffer after the commit.</param>
    /// <param name="info">A number that belongs to the data, see <see cref="GeometryBuffer.Info"/>.</param>
    /// <param name="usage">The usage of the buffer.</param>
    /// <param name="hostVisible">Whether the CPU writes to the buffer directly.</param>
    /// <param name="async">Whether to use the transfer queue. Has no effect on host visible buffers.</param>
    /// <param name="debugName">The name of a new buffer.</param>
    /// <returns>The error of a failed upload. Nothing is staged then.</returns>
    public ResultCode Stage(
        IContext context,
        T[] data,
        int count,
        int info,
        BufferUsageBits usage,
        bool hostVisible,
        bool async,
        string debugName
    )
    {
        if (count == 0)
        {
            Discard();
        }
        else
        {
            var buffer = Rent(context, count, usage, hostVisible, async, debugName);
            if (!buffer.Buffer.Valid)
            {
                buffer.Dispose();
                return ResultCode.OutOfMemory;
            }
            if (async && !hostVisible)
            {
                Upload = buffer.UploadAsync(data, count);
            }
            else
            {
                var result = buffer.Upload(data, 0, count, 0);
                if (result != ResultCode.Ok)
                {
                    buffer.Dispose();
                    return result;
                }
            }
            _staged = buffer;
        }
        _stagedCount = count;
        _stagedInfo = info;
        _hasStaged = true;
        return ResultCode.Ok;
    }

    public override void Commit(SubmitTimeline? timeline)
    {
        if (!_hasStaged)
        {
            return;
        }
        if (_current is { HostVisible: true } former && timeline is not null && _staged is not null)
        {
            // Work that is recorded but not submitted yet may read it, too
            (_retired ??= []).Enqueue((former, timeline.NextSerial));
        }
        else
        {
            _current?.Dispose(); // The context frees the memory once the GPU has finished with it
        }
        _current = _staged;
        Buffer = _current?.Buffer ?? BufferResource.Null;
        Count = _stagedCount;
        Info = _stagedInfo;
        ClearStaged();
        if (_current is null)
        {
            ReleaseFormer();
        }
    }

    public override void Recycle(SubmitTimeline timeline)
    {
        while (_retired is not null && _retired.TryPeek(out var oldest) && timeline.IsCompleted(oldest.Serial))
        {
            _retired.Dequeue();
            _free?.Dispose();
            _free = oldest.Buffer;
        }
    }

    public override void Discard()
    {
        _staged?.Dispose();
        ClearStaged();
    }

    public override void Release()
    {
        Discard();
        ReleaseFormer();
        Disposer.DisposeAndRemove(ref _current);
        Buffer = BufferResource.Null;
        Count = 0;
        Info = 0;
    }

    private ElementBuffer<T> Rent(
        IContext context,
        int count,
        BufferUsageBits usage,
        bool hostVisible,
        bool async,
        string debugName
    )
    {
        // No frame has used the staged buffer. Without reusing it, updates would pile up buffers while nothing is
        // rendered, since the context only frees them when it submits.
        // Only the transfer queue does not wait for an earlier copy of the graphics queue, which could overwrite the
        // new data.
        var unused = _staged;
        if (async && !hostVisible && Upload is null)
        {
            unused?.Dispose();
            unused = null;
        }
        ClearStaged();
        if (unused is null)
        {
            unused = _free;
            _free = null;
        }
        if (unused is not null)
        {
            if (unused.HostVisible == hostVisible && unused.Capacity >= count)
            {
                return unused;
            }
            unused.Dispose();
        }
        var capacity = count;
        if (hostVisible && _current is not null)
        {
            // It probably grows again
            capacity = count > _current.Capacity ? (int)Math.Min(count * 3L / 2, int.MaxValue) : _current.Capacity;
        }
        return new ElementBuffer<T>(context, capacity, usage, hostVisible, debugName);
    }

    private void ClearStaged()
    {
        _staged = null;
        _hasStaged = false;
        Upload = null;
    }

    private void ReleaseFormer()
    {
        Disposer.DisposeAndRemove(ref _free);
        while (_retired is not null && _retired.TryDequeue(out var retired))
        {
            retired.Buffer.Dispose();
        }
    }
}
