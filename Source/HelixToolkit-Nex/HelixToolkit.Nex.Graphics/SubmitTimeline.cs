namespace HelixToolkit.Nex.Graphics;

/// <summary>
/// Numbers the command buffer submissions of one <see cref="IContext"/> and tracks which of them the
/// GPU has finished.
/// <para>
/// Every <see cref="IContext.Submit(ICommandBuffer, in TextureHandle, KeyedMutexSyncInfo)"/> gets the
/// next serial, starting at 1. A context records one command buffer at a time, so GPU work recorded
/// now, and host-visible data written now for that work, is read no earlier than the submit numbered
/// <see cref="NextSerial"/>. Once <see cref="IsCompleted"/> returns <see langword="true"/> for that
/// serial, the GPU no longer reads the data and the host may overwrite it.
/// </para>
/// <para>
/// <see cref="RingFixSizeBuffer{T}"/> and <see cref="RingElementBuffer{T}"/> use this to reuse a slot
/// only after every submit that may read it has completed, however many times they advance per
/// submit.
/// </para>
/// <para>
/// Use it from the thread that records and submits on the context. It polls the context while holding
/// its own lock, so polling it from another thread while that thread records can deadlock against the
/// context's submit lock.
/// </para>
/// </summary>
public sealed class SubmitTimeline
{
    private readonly IContext _context;
    private readonly Lock _lock = new();

    // Handles of the submits that have not been seen complete yet, oldest first, as a circular queue.
    // They are the serials _completedSerial + 1 .. _nextSerial - 1, in order.
    private SubmitHandle[] _pending = new SubmitHandle[8];
    private int _head;
    private int _count;
    private ulong _nextSerial = 1;
    private ulong _completedSerial;

    /// <summary>
    /// Creates the timeline of <paramref name="context"/>. Called by the context implementation.
    /// </summary>
    /// <param name="context">The context whose submits are tracked. Used to poll and wait on submit handles.</param>
    public SubmitTimeline(IContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context;
    }

    /// <summary>
    /// Gets the serial the next submit will get. Data written now is read no earlier than this submit.
    /// </summary>
    public ulong NextSerial
    {
        get
        {
            lock (_lock)
            {
                return _nextSerial;
            }
        }
    }

    /// <summary>
    /// Gets the highest serial such that it and every earlier submit have completed on the GPU.
    /// </summary>
    public ulong CompletedSerial
    {
        get
        {
            lock (_lock)
            {
                Poll();
                return _completedSerial;
            }
        }
    }

    /// <summary>
    /// Records a submit. Context implementations call this once per
    /// <see cref="IContext.Submit(ICommandBuffer, in TextureHandle, KeyedMutexSyncInfo)"/>, with the
    /// handle it returns.
    /// </summary>
    /// <param name="handle">The handle of the submit. An empty handle counts as already complete.</param>
    /// <returns>The serial of the submit.</returns>
    public ulong OnSubmitted(in SubmitHandle handle)
    {
        lock (_lock)
        {
            // Retire finished submits first, so the queue stays as short as the GPU is behind.
            Poll();
            if (_count == _pending.Length)
            {
                var grown = new SubmitHandle[_pending.Length * 2];
                for (var i = 0; i < _count; ++i)
                {
                    grown[i] = _pending[(_head + i) % _pending.Length];
                }
                _pending = grown;
                _head = 0;
            }
            _pending[(_head + _count) % _pending.Length] = handle;
            ++_count;
            var serial = _nextSerial++;
            Poll();
            return serial;
        }
    }

    /// <summary>
    /// Returns whether the submit numbered <paramref name="serial"/> and every earlier submit have
    /// completed on the GPU. Serial 0 is always complete; <see cref="NextSerial"/> and later are not.
    /// Never blocks.
    /// </summary>
    /// <param name="serial">The serial to test.</param>
    public bool IsCompleted(ulong serial)
    {
        lock (_lock)
        {
            if (serial <= _completedSerial)
            {
                return true;
            }
            if (serial >= _nextSerial)
            {
                return false;
            }
            Poll();
            return serial <= _completedSerial;
        }
    }

    /// <summary>
    /// Blocks until the submit numbered <paramref name="serial"/> and every earlier submit have
    /// completed.
    /// </summary>
    /// <param name="serial">The serial to wait for.</param>
    /// <returns>
    /// <see langword="false"/> if <paramref name="serial"/> is <see cref="NextSerial"/> or later: that
    /// submit has not happened yet, so waiting for it would never end.
    /// </returns>
    public bool WaitFor(ulong serial)
    {
        lock (_lock)
        {
            if (serial >= _nextSerial)
            {
                return serial <= _completedSerial;
            }
            while (_completedSerial < serial && _count > 0)
            {
                // An empty handle is complete, and waiting on one would idle the whole device.
                if (!_context.IsReady(_pending[_head]))
                {
                    // Keep the command buffer for its owner to recycle: only observe the fence.
                    _context.Wait(_pending[_head], reset: false);
                }
                Dequeue();
            }
            return true;
        }
    }

    private void Poll()
    {
        while (_count > 0 && _context.IsReady(_pending[_head]))
        {
            Dequeue();
        }
    }

    private void Dequeue()
    {
        _pending[_head] = SubmitHandle.Null;
        _head = (_head + 1) % _pending.Length;
        --_count;
        ++_completedSerial;
    }
}
