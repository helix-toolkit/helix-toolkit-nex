namespace HelixToolkit.Nex.Rendering;

/// <summary>
/// Identifies a displayed frame. All viewports drawn for the same display refresh share it, even if a UI
/// host renders and submits each of them separately.
/// </summary>
/// <param name="Id">
/// The number of the displayed frame, starting at 1. Compare it, not <paramref name="Time"/>, to detect a
/// new frame: time can stand still between two frames.
/// </param>
/// <param name="Time">
/// The time of the frame on a monotonic clock that starts at zero with the first frame. Use it to
/// measure elapsed time.
/// </param>
public readonly record struct FrameInfo(ulong Id, TimeSpan Time);
