namespace HelixToolkit.Nex.Engine;

public partial class Engine
{
    private readonly string _tracerName;

    /// <summary>
    /// The tracer of this engine, or the null tracer while tracing is disabled. Updated every frame.
    /// </summary>
    private ITracer _tracer = NullTracer.Instance;

    private void TraceFrame()
    {
        if (!_tracer.IsEnabled)
        {
            return;
        }
        var frame = Frame;
        _tracer.TraceEvent("FrameIndex", _frameIndex);
        _tracer.TraceEvent("Frame.Id", frame.Id);
        _tracer.TraceEvent("Frame.Time", frame.Time.TotalMilliseconds);
        _tracer.TraceEvent("PendingPickings", _pendingPickings.Count);
    }

    private void TraceWorld(IRenderDataProvider? world)
    {
        if (world is null || !_tracer.IsEnabled)
        {
            return;
        }
        _tracer.TraceEvent("World.FrameId", world.FrameId);
        _tracer.TraceEvent("World.DeltaTime", world.DeltaTime * 1000.0);
    }
}
