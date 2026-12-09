using HelixToolkit.Nex.Graphics;

namespace HelixToolkit.Nex.Avalonia;

/// <summary>
/// Result of acquiring a shared output buffer for the engine write.
/// </summary>
public enum EngineAcquireResult
{
    /// <summary>The buffer was acquired and may be rendered into.</summary>
    Acquired,

    /// <summary>The keyed mutex could not be acquired before the timeout; the frame must be skipped.</summary>
    Timeout,

    /// <summary>The keyed mutex was abandoned; the shared output resources must be recreated.</summary>
    Abandoned,
}

/// <summary>
/// Abstracts the per-viewport shared engine output resource and its synchronization, hiding the
/// platform difference between the Windows path (D3D11 shared NT-handle texture + keyed mutex) and
/// the Linux path (exportable Vulkan external memory + semaphore). The control selects one concrete
/// bridge based on the host operating system and drives it each frame: the engine renders into
/// <see cref="EngineTarget"/>, the presenter imports <see cref="CreateImportDescription"/> through
/// <c>ICompositionGpuInterop</c>, and <see cref="CreateSurfaceSync"/> serializes the compositor read.
/// <para>
/// On Windows the engine write can be synchronized two ways. By default the control brackets the
/// submit with explicit D3D11 <c>AcquireSync</c>/<c>ReleaseSync</c> calls. When the Vulkan device has
/// <c>VK_KHR_win32_keyed_mutex</c> enabled and the host opts in, the bridge instead returns a
/// <see cref="KeyedMutexSyncType.D3D11SharedFence"/> structure from <see cref="EngineSyncInfo"/> and
/// the GPU queue acquires key 0 and releases key 1, keeping the UI thread out of the handoff.
/// </para>
/// </summary>
public interface IEngineOutputBridge : IDisposable
{
    /// <summary>
    /// The engine render target the offscreen frame is rendered into. Backed by the shared texture
    /// (Windows) or the exportable Vulkan image (Linux).
    /// </summary>
    TextureHandle EngineTarget { get; }

    /// <summary>
    /// Builds the platform-neutral description of the shared image for import by the Avalonia
    /// compositor through <c>ICompositionGpuInterop</c>.
    /// </summary>
    /// <returns>A description carrying the image dimensions, format, and platform handle union.</returns>
    SharedImageDescription CreateImportDescription();

    /// <summary>
    /// The synchronization info passed to <c>Engine.Submit</c> for the engine write. On Windows this
    /// is <c>default</c> for the D3D11 fallback, where the control acquires and releases the keyed
    /// mutex through <see cref="AcquireForEngine"/> and <see cref="ReleaseForCompositor"/>. When
    /// Vulkan keyed-mutex engine sync is enabled it carries
    /// <see cref="KeyedMutexSyncType.D3D11SharedFence"/> sync info with the imported memory handles
    /// and acquire/release keys. On Linux it carries the exported binary semaphore handles
    /// (<see cref="KeyedMutexSyncType.ExternalSemaphore"/>) the engine signals/waits to serialize its
    /// write against the compositor read.
    /// </summary>
    KeyedMutexSyncInfo EngineSyncInfo { get; }

    /// <summary>
    /// Whether the control must bracket the engine write with <see cref="AcquireForEngine"/>,
    /// <see cref="Engine.WaitForLastSubmit"/>, and <see cref="ReleaseForCompositor"/>. This is true
    /// for the Windows D3D11 keyed-mutex fallback; it is false when the submit itself owns the
    /// synchronization (Windows Vulkan keyed mutex or Linux external semaphores).
    /// </summary>
    bool RequiresUiThreadHandoff => true;

    /// <summary>
    /// Creates the surface-update synchronization used by the presenter to serialize the compositor
    /// read of the shared image (keyed mutex on Windows, semaphore on Linux).
    /// </summary>
    /// <returns>An <see cref="ISurfaceUpdateSync"/> matching the active platform path.</returns>
    ISurfaceUpdateSync CreateSurfaceSync();

    /// <summary>
    /// Recreates the shared output resources at the new size, releasing the previous ones. Called
    /// when the control size changes to nonzero dimensions.
    /// </summary>
    /// <param name="width">The new width in pixels.</param>
    /// <param name="height">The new height in pixels.</param>
    void Resize(uint width, uint height);

    /// <summary>
    /// Advances to the next output buffer after a frame has been rendered and handed to the presenter.
    /// A multi-buffered bridge rotates its write target so the engine can render the next frame into a
    /// free buffer while the compositor still reads the previously presented one, decoupling the
    /// engine from the compositor read and removing the single-texture keyed-mutex/semaphore stall.
    /// Single-buffered implementations treat this as a no-op.
    /// </summary>
    void AdvanceFrame();

    /// <summary>
    /// Acquires the shared image for the engine write when the D3D11 fallback is active. Windows
    /// implementations use the D3D11 keyed mutex directly in that mode. Platforms whose engine
    /// submit already owns the synchronization (Linux semaphores and Windows Vulkan keyed-mutex
    /// engine sync) treat this as a no-op.
    /// </summary>
    /// <returns>
    /// <see cref="EngineAcquireResult.Acquired"/> when the buffer is writable;
    /// <see cref="EngineAcquireResult.Timeout"/> when this frame must be skipped; or
    /// <see cref="EngineAcquireResult.Abandoned"/> when the resources must be recreated.
    /// </returns>
    EngineAcquireResult AcquireForEngine() => EngineAcquireResult.Acquired;

    /// <summary>
    /// Releases the shared image to the compositor after the engine write has completed. Must only be
    /// called after the GPU work has finished, so the compositor cannot observe a partially written
    /// frame.
    /// </summary>
    /// <returns><see langword="true"/> when the image was handed off; otherwise <see langword="false"/>.</returns>
    bool ReleaseForCompositor() => true;

    /// <summary>
    /// Releases an acquired shared image without handing it to the compositor, used when a frame was
    /// not rendered after <see cref="AcquireForEngine"/> succeeded.
    /// </summary>
    void AbortFrame() { }
}
