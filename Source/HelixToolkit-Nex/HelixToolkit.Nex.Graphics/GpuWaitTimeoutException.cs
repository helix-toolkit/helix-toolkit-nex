namespace HelixToolkit.Nex.Graphics;

/// <summary>
/// Thrown when submitted GPU work did not complete within <see cref="GraphicsSettings.GpuWaitTimeout"/>.
/// The work may still be running, so its resources are not recycled. Usually the GPU hangs and the
/// context, with the engine using it, has to be replaced.
/// </summary>
public sealed class GpuWaitTimeoutException : TimeoutException
{
    /// <summary>
    /// Initializes a new instance of the <see cref="GpuWaitTimeoutException"/> class.
    /// </summary>
    /// <param name="message">Describes what was waited for.</param>
    public GpuWaitTimeoutException(string message)
        : base(message) { }
}
