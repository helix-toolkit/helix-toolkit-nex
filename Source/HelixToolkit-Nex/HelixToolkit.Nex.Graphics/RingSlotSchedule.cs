namespace HelixToolkit.Nex.Graphics;

/// <summary>
/// Chooses the slots of a ring buffer so that a slot is written only after every submit that may read
/// it has completed (see <see cref="SubmitTimeline"/>).
/// <para>
/// When a ring leaves a slot, the slot is tagged with <see cref="SubmitTimeline.NextSerial"/>: every
/// read of it was recorded into that submit or an earlier one. On <see cref="Advance"/> the next slot in
/// ring order (the oldest) is reused only if its tag has completed. Otherwise the ring grows by a fresh
/// slot inserted at that position, so the hot path never stalls; growth stops once the ring covers all
/// the work in flight, after which advancing allocates nothing. Past <see cref="MaxRingSize"/> slots
/// the ring waits for the oldest slot instead, unless the work still recording reads that slot: then
/// it keeps growing, by one slot per advance until the next submit, because every such slot is still
/// needed by the command buffer being recorded.
/// </para>
/// </summary>
internal sealed class RingSlotSchedule
{
    /// <summary>
    /// The size past which a ring waits for its oldest slot instead of growing.
    /// </summary>
    public const int MaxRingSize = 256;

    private static readonly ILogger _logger = LogManager.Create<RingSlotSchedule>();

    private readonly SubmitTimeline _timeline;
    private readonly string? _debugName;
    private ulong[] _retireSerials;
    private int _current;

    public RingSlotSchedule(SubmitTimeline timeline, int ringSize, string? debugName)
    {
        _timeline = timeline;
        _debugName = debugName;
        _retireSerials = new ulong[ringSize];
    }

    public int Count => _retireSerials.Length;

    public int Current => _current;

    /// <summary>
    /// Moves to the next slot.
    /// </summary>
    /// <param name="insert">
    /// <see langword="true"/> when the returned index is a new slot: the caller must insert a fresh
    /// slot at that index, shifting the slots at and after it up by one.
    /// </param>
    /// <returns>The index of the new current slot.</returns>
    public int Advance(out bool insert)
    {
        insert = false;
        _retireSerials[_current] = _timeline.NextSerial;
        var next = (_current + 1) % _retireSerials.Length;
        var serial = _retireSerials[next];
        // Grow if the oldest slot is still in flight. At the size limit, wait for it instead, unless the
        // work still being recorded reads it (only possible when every slot was used since the last
        // submit): then grow anyway.
        if (
            !_timeline.IsCompleted(serial)
            && (_retireSerials.Length < MaxRingSize || !_timeline.WaitFor(serial))
        )
        {
            Insert(next);
            insert = true;
        }
        _current = next;
        return next;
    }

    private void Insert(int index)
    {
        var grown = new ulong[_retireSerials.Length + 1];
        Array.Copy(_retireSerials, 0, grown, 0, index);
        Array.Copy(_retireSerials, index, grown, index + 1, _retireSerials.Length - index);
        _retireSerials = grown;
        if (_current >= index)
        {
            ++_current;
        }
        if (grown.Length == MaxRingSize + 1)
        {
            _logger.LogWarning(
                "Ring buffer '{Name}' outgrew {Max} slots: more data is in flight than expected.",
                _debugName,
                MaxRingSize
            );
        }
        else
        {
            _logger.LogDebug(
                "Ring buffer '{Name}' grew to {Count} slots to avoid overwriting data the GPU may still read.",
                _debugName,
                grown.Length
            );
        }
    }

    /// <summary>
    /// Inserts <paramref name="item"/> into <paramref name="array"/> at <paramref name="index"/>.
    /// </summary>
    public static void InsertAt<T>(ref T[] array, int index, T item)
    {
        var grown = new T[array.Length + 1];
        Array.Copy(array, 0, grown, 0, index);
        grown[index] = item;
        Array.Copy(array, index, grown, index + 1, array.Length - index);
        array = grown;
    }
}
