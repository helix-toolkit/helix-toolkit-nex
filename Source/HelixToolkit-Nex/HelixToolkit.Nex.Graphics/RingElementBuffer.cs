namespace HelixToolkit.Nex.Graphics;

/// <summary>
/// A ring buffer that maintains multiple <see cref="ElementBuffer{T}"/> instances
/// and rotates through them to avoid GPU/CPU contention.
/// <para>
/// The GPU reads the slots of submits still in flight while the CPU writes the current slot —
/// providing zero-stall uploads for per-frame data such as point clouds, particle systems, or dynamic
/// instance data.
/// </para>
/// <para>
/// Call <see cref="Advance"/> before writing new data, and write only the current slot after it. A
/// slot is reused only once every submit that may read it has completed (tracked by the context's
/// <see cref="IContext.SubmitTimeline"/>); if the oldest slot is still in flight the ring grows by a
/// fresh, empty slot instead of overwriting it. Any number of advances per submit is therefore safe,
/// and the initial ring size is only a hint: after warm-up, advancing allocates nothing.
/// </para>
/// <para>
/// A writer that patches only the changed elements must know what the current slot already holds:
/// a reused slot keeps the data of its last write, and a fresh slot is empty. Tag each write with
/// <see cref="CurrentVersion"/> and, after advancing, patch the changes newer than the slot's version
/// (or upload everything if the slot is older than the last full upload).
/// </para>
/// </summary>
/// <typeparam name="T">The unmanaged element type stored in each buffer.</typeparam>
public sealed class RingElementBuffer<T> : IDisposable
    where T : unmanaged
{
    private static readonly ILogger _logger = LogManager.Create<RingElementBuffer<T>>();

    private readonly IContext _context;
    private readonly RingSlotSchedule _schedule;
    private readonly BufferUsageBits _usage;
    private readonly string? _debugName;
    private ElementBuffer<T>[] _buffers;
    private ulong[] _versions;
    private int _currentIndex;
    private int _createdCount;
    private bool _disposed;

    /// <summary>
    /// Gets the number of buffer slots in the ring. Starts at the constructor's ring size and grows
    /// when every slot is still in flight on <see cref="Advance"/>.
    /// </summary>
    public int RingSize => _buffers.Length;

    /// <summary>
    /// Gets or sets a caller-defined version of the data in the current slot. A slot that was never
    /// written has version 0. Writers that patch only changed elements set it after each write and
    /// compare it after <see cref="Advance"/> to find what the slot is missing.
    /// </summary>
    public ulong CurrentVersion
    {
        get => _versions[_currentIndex];
        set => _versions[_currentIndex] = value;
    }

    /// <summary>
    /// Gets the index of the current (writable) buffer slot.
    /// </summary>
    public int CurrentIndex => _currentIndex;

    public bool HostVisible { get; }

    /// <summary>
    /// Gets the <see cref="ElementBuffer{T}"/> that is currently active for writing.
    /// After calling <see cref="Advance"/>, this becomes the next slot in the ring.
    /// </summary>
    public ElementBuffer<T> Current => _buffers[_currentIndex];

    /// <summary>
    /// Gets the GPU buffer handle of the current active buffer.
    /// </summary>
    public BufferResource Buffer => Current.Buffer;

    /// <summary>
    /// Gets the GPU address of the current active buffer.
    /// </summary>
    public ulong GpuAddress => Current.Buffer.GpuAddress;

    /// <summary>
    /// Gets the element count of the current active buffer.
    /// </summary>
    public int Count => Current.Count;

    /// <summary>
    /// Gets the capacity (in elements) of the current active buffer.
    /// </summary>
    public int Capacity => Current.Capacity;

    /// <summary>
    /// Provides a pointer to the mapped memory of the current buffer if it is host-visible;
    /// </summary>
    public nint MappedPointer => HostVisible ? Current.MappedPointer : nint.Zero;

    /// <summary>
    /// Creates a new ring buffer with the specified number of slots.
    /// </summary>
    /// <param name="context">The graphics context for GPU buffer creation.</param>
    /// <param name="ringSize">
    /// Initial number of buffer slots: the expected number of advances per frame times the number of
    /// frames in flight (e.g., <see cref="GraphicsSettings.MaxFrameInFlight"/>). The ring grows past it
    /// when needed.
    /// </param>
    /// <param name="initialCapacity">Initial element capacity per slot.</param>
    /// <param name="usage">Buffer usage flags applied to every slot.</param>
    /// <param name="debugName">Optional debug label prefix. Each slot is suffixed with its index.</param>
    public RingElementBuffer(
        IContext context,
        int ringSize,
        int initialCapacity,
        BufferUsageBits usage = BufferUsageBits.Storage,
        bool hostVisible = true,
        string? debugName = null
    )
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(ringSize, 1, nameof(ringSize));
        ArgumentOutOfRangeException.ThrowIfNegative(initialCapacity, nameof(initialCapacity));
        HostVisible = hostVisible;
        _context = context;
        _usage = usage;
        _debugName = debugName;
        _schedule = new RingSlotSchedule(context.SubmitTimeline, ringSize, debugName);
        _buffers = new ElementBuffer<T>[ringSize];
        _versions = new ulong[ringSize];
        for (int i = 0; i < ringSize; i++)
        {
            _buffers[i] = CreateSlot(initialCapacity);
        }
    }

    private ElementBuffer<T> CreateSlot(int capacity)
    {
        var index = _createdCount++;
        return new ElementBuffer<T>(
            _context,
            capacity,
            _usage,
            hostVisible: HostVisible,
            debugName: _debugName is not null ? $"{_debugName}[{index}]" : null
        );
    }

    /// <summary>
    /// Advances the ring to the next buffer slot. Call this <b>before</b> writing any data, each time
    /// new data is written: the slot it moves to is never one that a submit still in flight may read.
    /// The slot keeps the data of its last write (see <see cref="CurrentVersion"/>), or is empty if the
    /// ring just grew. Readers must fetch <see cref="Buffer"/> / <see cref="GpuAddress"/> after the
    /// advance.
    /// </summary>
    public void Advance()
    {
        var capacity = Current.Capacity;
        _currentIndex = _schedule.Advance(out var insert);
        if (insert)
        {
            // Start the fresh slot at the capacity of the one it follows, to skip an immediate resize.
            RingSlotSchedule.InsertAt(ref _buffers, _currentIndex, CreateSlot(capacity));
            RingSlotSchedule.InsertAt(ref _versions, _currentIndex, 0ul);
        }
    }

    /// <summary>
    /// Advances to the next ring slot and records a GPU-side buffer copy from the
    /// previous slot into the new one.
    /// <para>
    /// The copy command is recorded into <paramref name="cmdBuf"/> and executes on the GPU timeline,
    /// after any host write made now. Patch the changed elements with GPU commands recorded after the
    /// copy (for example <c>ICommandBuffer.UpdateBuffer</c>), not with host writes such as
    /// <see cref="WriteDynamic(int, Action{SafeWriteContext})"/> or <see cref="WriteElement(T, int)"/>:
    /// the copy would overwrite those.
    /// </para>
    /// </summary>
    /// <param name="cmdBuf">The command buffer to record the copy into.</param>
    /// <returns><c>true</c> if a copy was recorded; <c>false</c> if the previous
    /// slot was empty (nothing to copy).</returns>
    public bool AdvanceWithCopy(ICommandBuffer cmdBuf)
    {
        // Keep the slot itself, not its index: Advance may insert a fresh slot before it.
        var prev = Current;
        Advance();

        var cur = Current;

        if (prev.Count <= 0 || !prev.Buffer.Valid)
        {
            return false;
        }

        // Ensure the destination slot can hold the data.
        cur.EnsureCapacity(prev.Count);

        unsafe
        {
            var byteSize = (size_t)(prev.Count * sizeof(T));
            cmdBuf.CopyBuffer(prev.Buffer, 0, cur.Buffer, 0, byteSize);
        }

        // Sync the CPU-side element count so that subsequent reads
        // (e.g. draw-call count) reflect the copied data.
        cur.Count = prev.Count;

        return true;
    }

    /// <summary>
    /// Ensures that the current buffer has at least <paramref name="minCapacity"/> elements.
    /// If the buffer is too small it is resized (the old buffer is disposed internally
    /// by <see cref="ElementBuffer{T}"/>).
    /// </summary>
    /// <param name="minCapacity">Minimum required element count.</param>
    /// <returns><see cref="ResultCode.Ok"/> on success.</returns>
    public ResultCode EnsureCapacity(int minCapacity)
    {
        return Current.EnsureCapacity(minCapacity);
    }

    /// <summary>
    /// Writes data into the current buffer using a delegate that receives a
    /// <see cref="SafeWriteContext"/> for direct mapped-memory writes.
    /// </summary>
    /// <param name="totalCount">Total element count to write.</param>
    /// <param name="writeAction">
    /// A callback that performs the actual memory writes via the supplied
    /// <see cref="SafeWriteContext"/>.
    /// </param>
    /// <returns><see cref="ResultCode.Ok"/> on success.</returns>
    public ResultCode WriteDynamic(int totalCount, Action<SafeWriteContext> writeAction)
    {
        return Current.WriteDynamic(totalCount, writeAction);
    }

    /// <summary>
    /// Writes data into the current buffer using a state-based delegate to avoid heap allocations from closures.
    /// </summary>
    /// <typeparam name="TState">The type of the state object passed to <paramref name="writeAction"/>.</typeparam>
    /// <param name="totalCount">Total element count to write.</param>
    /// <param name="state">The state object to pass to <paramref name="writeAction"/>.</param>
    /// <param name="writeAction">A callback that performs the actual memory writes.</param>
    /// <returns><see cref="ResultCode.Ok"/> on success.</returns>
    public ResultCode WriteDynamic<TState>(int totalCount, TState state, Action<SafeWriteContext, TState> writeAction)
    {
        return Current.WriteDynamic(totalCount, state, writeAction);
    }

    /// <summary>
    /// Uploads a <see cref="FastList{T}"/> to the current buffer.
    /// </summary>
    public ResultCode Upload(FastList<T> data, int offset = 0)
    {
        return Current.Upload(data, 0, data.Count, offset);
    }

    /// <summary>
    /// Writes the specified data to the current target at the given index.
    /// </summary>
    /// <param name="data">A reference to the data to write. The data may be modified during the write process.</param>
    /// <param name="index">The zero-based index specifying the target location for the write.</param>
    /// <returns>A ResultCode value indicating the outcome of the write operation.</returns>
    public ResultCode WriteElement(T data, int index)
    {
        return WriteElement(ref data, index);
    }

    /// <summary>
    /// Writes the specified data to the current target at the given index.
    /// </summary>
    /// <param name="data">A reference to the data to write. The data may be modified during the write process.</param>
    /// <param name="index">The zero-based index specifying the target location for the write.</param>
    /// <returns>A ResultCode value indicating the outcome of the write operation.</returns>
    public ResultCode WriteElement(ref T data, int index)
    {
        return Current.WriteElement(ref data, index);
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
