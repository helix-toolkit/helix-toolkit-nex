namespace HelixToolkit.Nex.Graphics;

/// <summary>
/// Provides global configuration settings for the graphics system.
/// </summary>
/// <remarks>
/// These settings control various aspects of graphics rendering behavior including debugging,
/// mipmapping, and hardware feature support.
/// </remarks>
public static class GraphicsSettings
{
    /// <summary>
    /// Gets or sets a value indicating whether debug mode is enabled.
    /// </summary>
    /// <value>
    /// True to enable validation layers and debug output; false otherwise.
    /// Default is true.
    /// </value>
    public static bool EnableDebug { get; set; } = true; // Enable debug mode by default

    /// <summary>
    /// Gets or sets a value indicating whether sampler mipmapping is disabled.
    /// </summary>
    /// <value>
    /// True to disable mipmaps in samplers; false to enable them.
    /// Default is false (mipmaps are enabled).
    /// </value>
    public static bool SamplerMip_Disabled { get; set; } = false; // Enable mipmaps by default

    /// <summary>
    /// Gets or sets a value indicating whether mesh shaders are supported.
    /// </summary>
    /// <value>
    /// True if mesh shader support is enabled; false otherwise.
    /// Default is false.
    /// </value>
    /// <remarks>
    /// Mesh shaders are a modern GPU feature that may not be available on all hardware.
    /// </remarks>
    public static bool SupportMeshShader { get; set; } = false;

    /// <summary>
    /// Gets or sets the priority level for the upload thread.
    /// </summary>
    /// <remarks>Adjusting the thread priority can impact the performance of upload operations relative to
    /// other threads. Use higher priorities for time-sensitive uploads and lower priorities to reduce interference with
    /// other tasks.</remarks>
    public static ThreadPriority UploadThreadPriority { get; set; } = ThreadPriority.AboveNormal;

    /// <summary>
    ///
    /// </summary>
    public static Format IntermediateTargetFormat = Format.RGBA_F16;

    /// <summary>
    /// Default format of the scene depth buffer. An engine picks its format when it is built and adds a
    /// stencil aspect if a render node needs one, see <see cref="RenderTargetFormats"/>.
    /// </summary>
    public static Format DepthBufferFormat = Format.Z_F32;

    /// <summary>
    ///
    /// </summary>
    public const Format MeshIdTexFormat = Format.RG_F32;

    /// <summary>
    ///
    /// </summary>
    public static uint MaxFrameInFlight = 2;

    /// <summary>
    /// Maximum number of picking requests accepted within a single frame. Each accepted request occupies a distinct Request Slot and a distinct 8-byte region of the frame's picking staging buffer.
    /// </summary>
    public const uint MaxRequestsPerFrame = 64;

    /// <summary>
    ///
    /// </summary>
    public static uint MaxNumSwapChains = 2;

    private static TimeSpan _gpuWaitTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Gets or sets how long the CPU waits for submitted GPU work before it gives up with a
    /// <see cref="GpuWaitTimeoutException"/>, so a hung GPU cannot block the calling thread forever.
    /// Default is 10 seconds.
    /// </summary>
    /// <remarks>
    /// Raise it when single submits legitimately take longer. <see cref="Timeout.InfiniteTimeSpan"/>
    /// waits without a limit, for example while a GPU debugger holds back the work.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">The value is neither positive nor infinite.</exception>
    public static TimeSpan GpuWaitTimeout
    {
        get => _gpuWaitTimeout;
        set
        {
            if (value <= TimeSpan.Zero && value != Timeout.InfiniteTimeSpan)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(value),
                    value,
                    "The GPU wait timeout must be positive or Timeout.InfiniteTimeSpan."
                );
            }
            _gpuWaitTimeout = value;
        }
    }
}
