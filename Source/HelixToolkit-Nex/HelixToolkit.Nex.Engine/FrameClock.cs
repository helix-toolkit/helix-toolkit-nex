namespace HelixToolkit.Nex.Engine;

/// <summary>
/// Decides which <see cref="Engine.BeginFrame()"/> calls belong to the same displayed frame.
/// </summary>
internal sealed class FrameClock(TimeProvider? timeProvider = null)
{
    /// <summary>
    /// A composition time that is older than the latest one by more than this comes from a restarted
    /// clock. Otherwise it comes from a viewport that renders late.
    /// </summary>
    internal static readonly TimeSpan ClockResetThreshold = TimeSpan.FromSeconds(1);

    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private TimeSpan? _compositionTime;
    private long _frameTimestamp;

    /// <summary>
    /// Gets the current frame. Its id is 0 before the first frame.
    /// </summary>
    public FrameInfo Current { get; private set; }

    /// <summary>
    /// Starts a new frame.
    /// </summary>
    public void Advance()
    {
        StartFrame(GetElapsed(), null);
    }

    /// <summary>
    /// Starts a new frame, or stays in the current one if <paramref name="compositionTime"/> is not newer.
    /// </summary>
    public void Advance(TimeSpan compositionTime)
    {
        if (_compositionTime is not { } last || last - compositionTime > ClockResetThreshold)
        {
            // The two times are not comparable
            StartFrame(GetElapsed(), compositionTime);
        }
        else if (compositionTime > last)
        {
            StartFrame(compositionTime - last, compositionTime);
        }
    }

    private TimeSpan GetElapsed()
    {
        return Current.Id == 0 ? TimeSpan.Zero : _timeProvider.GetElapsedTime(_frameTimestamp);
    }

    private void StartFrame(TimeSpan elapsed, TimeSpan? compositionTime)
    {
        Current = new FrameInfo(Current.Id + 1, Current.Time + elapsed);
        _compositionTime = compositionTime;
        _frameTimestamp = _timeProvider.GetTimestamp();
    }
}
