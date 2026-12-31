namespace HelixToolkit.Nex.Graphics;

/// <summary>
/// A ring buffer that maintains multiple fixed-size GPU buffers, each exactly <c>sizeof(T)</c> bytes.
/// Rotates through them to avoid GPU/CPU contention when uploading a single struct, such as per-frame
/// or per-view constants.
/// <para>
/// Call <see cref="Advance"/> (or an <c>AdvanceAndUpdate</c> overload) before each write. A slot is
/// reused only once every submit that may read it has completed (tracked by the context's
/// <see cref="IContext.SubmitTimeline"/>); if the oldest slot is still in flight the ring grows by one
/// slot instead of overwriting it. Any number of advances per submit is therefore safe, and the
/// initial ring size is only a hint: after warm-up, advancing allocates nothing.
/// </para>
/// </summary>
/// <typeparam name="T">The unmanaged struct type stored in each buffer.</typeparam>
public sealed class RingFixSizeBuffer<T> : IDisposable
    where T : unmanaged
{
    private static readonly ILogger _logger = LogManager.Create<RingFixSizeBuffer<T>>();

    private readonly IContext _context;
    private readonly RingSlotSchedule _schedule;
    private readonly BufferUsageBits _usage;
    private readonly StorageType _storage;
    private readonly string? _debugName;
    private BufferResource[] _buffers;
    private int _currentIndex;
    private int _createdCount;
    private bool _disposed;

    /// <summary>
    /// Gets the number of buffer slots in the ring. Starts at the constructor's ring size and grows
    /// when every slot is still in flight on <see cref="Advance"/>.
    /// </summary>
    public int RingSize => _buffers.Length;

    /// <summary>
    /// Gets the index of the current (writable) buffer slot.
    /// </summary>
    public int CurrentIndex => _currentIndex;

    /// <summary>
    /// Gets the <see cref="BufferResource"/> that is currently active for writing.
    /// </summary>
    public BufferHandle Current => _buffers[_currentIndex];

    /// <summary>
    /// Gets the GPU buffer handle of the current active buffer.
    /// </summary>
    public BufferHandle Buffer => Current;

    /// <summary>
    /// Gets the GPU address of the current active buffer.
    /// </summary>
    public ulong GpuAddress => _buffers[_currentIndex].GpuAddress;

    /// <summary>
    /// Gets the size in bytes of each buffer slot, which is always <c>sizeof(T)</c>.
    /// </summary>
    public static unsafe int SizeInBytes => sizeof(T);

    /// <summary>
    /// Creates a new fixed-size ring buffer with the specified number of slots.
    /// Each slot holds exactly one <typeparamref name="T"/> (i.e., <c>sizeof(T)</c> bytes).
    /// </summary>
    /// <param name="context">The graphics context for GPU buffer creation.</param>
    /// <param name="ringSize">
    /// Initial number of buffer slots: the expected number of advances per frame times the number of
    /// frames in flight (e.g., <see cref="GraphicsSettings.MaxFrameInFlight"/>). The ring grows past it
    /// when needed.
    /// </param>
    /// <param name="usage">Buffer usage flags applied to every slot.</param>
    /// <param name="hostVisible">Whether the slots are host visible, so writes go directly to mapped memory.</param>
    /// <param name="debugName">Optional debug label prefix. Each slot is suffixed with its index.</param>
    public RingFixSizeBuffer(
        IContext context,
        int ringSize,
        BufferUsageBits usage = BufferUsageBits.Storage,
        bool hostVisible = true,
        string? debugName = null
    )
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(ringSize, 1, nameof(ringSize));
        _context = context;
        _usage = usage;
        _debugName = debugName;
        _storage = StorageType.Device;
        if (hostVisible)
        {
            _storage |= StorageType.HostVisible;
        }
        _schedule = new RingSlotSchedule(context.SubmitTimeline, ringSize, $"ring_{debugName ?? ""}");
        _buffers = new BufferResource[ringSize];
        for (int i = 0; i < ringSize; i++)
        {
            _buffers[i] = CreateSlot();
        }
    }

    private BufferResource CreateSlot()
    {
        return _context.CreateBuffer(
            new T(),
            _usage,
            _storage,
            $"ring_{_debugName ?? ""}[{_createdCount++}]"
        );
    }

    /// <summary>
    /// Advances the ring to the next buffer slot. Call this <b>before</b> writing any data, each time
    /// new data is written: the slot it moves to is never one that a submit still in flight may read.
    /// Readers must fetch <see cref="Current"/> / <see cref="GpuAddress"/> after the advance.
    /// </summary>
    public void Advance()
    {
        _currentIndex = _schedule.Advance(out var insert);
        if (insert)
        {
            RingSlotSchedule.InsertAt(ref _buffers, _currentIndex, CreateSlot());
        }
    }

    /// <summary>
    /// Writes a single <typeparamref name="T"/> value into the current buffer slot.
    /// </summary>
    /// <param name="cmdBuffer">The command buffer to record the update command into.</param>
    /// <param name="value">The value to upload.</param>
    /// <returns><see cref="ResultCode.Ok"/> on success.</returns>
    public ResultCode Update(ICommandBuffer cmdBuffer, ref T value)
    {
        return cmdBuffer.UpdateBuffer(Current, ref value);
    }

    /// <summary>
    /// Advances to the next ring slot then writes a single <typeparamref name="T"/> value.
    /// Equivalent to calling <see cref="Advance"/> followed by <see cref="Update"/>.
    /// </summary>
    /// <param name="cmdBuffer">The command buffer to record the update command into.</param>
    /// <param name="value">The value to upload.</param>
    /// <returns><see cref="ResultCode.Ok"/> on success.</returns>
    public ResultCode AdvanceAndUpdate(ICommandBuffer cmdBuffer, ref T value)
    {
        Advance();
        if (!Current.Valid)
        {
            return ResultCode.InvalidState;
        }
        return Update(cmdBuffer, ref value);
    }

    /// <summary>
    /// Writes a single <typeparamref name="T"/> value into the current buffer slot.
    /// </summary>
    /// <param name="value">The value to upload.</param>
    /// <returns><see cref="ResultCode.Ok"/> on success.</returns>
    public ResultCode Update(ref T value)
    {
        if (!Current.Valid)
        {
            return ResultCode.InvalidState;
        }
        // Route through the graphics interface so the backend performs the copy (directly into mapped
        // memory for host-visible buffers, or via staging otherwise) and sets the buffer's last-write
        // scope and dirty state correctly.
        return _context.Upload(Current, 0, ref value);
    }

    /// <summary>
    /// Advances to the next ring slot then writes a single <typeparamref name="T"/> value.
    /// Equivalent to calling <see cref="Advance"/> followed by <see cref="Update"/>.
    /// </summary>
    /// <param name="value">The value to upload.</param>
    /// <returns><see cref="ResultCode.Ok"/> on success.</returns>
    public ResultCode AdvanceAndUpdate(ref T value)
    {
        Advance();
        if (!Current.Valid)
        {
            return ResultCode.InvalidState;
        }
        return Update(ref value);
    }

    /// <summary>
    /// Resets all buffer slots, releasing GPU memory.
    /// </summary>
    public void Reset()
    {
        for (int i = 0; i < _buffers.Length; i++)
        {
            _buffers[i].Reset();
        }
    }

    #region IDisposable

    private void Dispose(bool disposing)
    {
        if (!_disposed)
        {
            if (disposing)
            {
                for (int i = 0; i < _buffers.Length; i++)
                {
                    _buffers[i].Dispose();
                }
            }
            _disposed = true;
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    #endregion
}
