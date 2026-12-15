using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;
using Avalonia.Rendering.Composition;
using Microsoft.Extensions.Logging;
using Microsoft.Win32.SafeHandles;
using Format = HelixToolkit.Nex.Graphics.Format;

namespace HelixToolkit.Nex.Avalonia;

/// <summary>
/// Avalonia <see cref="Control"/> that presents the shared engine output through a
/// <see cref="CompositionDrawingSurface"/> and <see cref="ICompositionGpuInterop"/> (the same interop
/// surface used by the AvaloniaUI <c>GpuInterop/D3DDemo</c> sample), rather than a WinUI-style
/// <c>SwapChainPanel</c> or DXGI swap chain.
/// </summary>
/// <remarks>
/// <para>
/// On attach the presenter obtains the compositor for the element, creates a
/// <see cref="CompositionDrawingSurface"/> and a <see cref="CompositionSurfaceVisual"/>, wires the
/// visual as the element's child visual, and attempts to acquire the GPU interop handshake through
/// <see cref="Compositor.TryGetCompositionGpuInterop"/>.
/// </para>
/// <para>
/// Each available frame is presented through <see cref="PresentAsync(SharedImageDescription, ISurfaceUpdateSync)"/>,
/// which imports the platform-neutral <see cref="SharedImageDescription"/> via
/// <see cref="ICompositionGpuInterop.ImportImage(IPlatformHandle, PlatformGraphicsExternalImageProperties)"/>
/// and updates the drawing surface through the supplied <see cref="ISurfaceUpdateSync"/>. The surface
/// visual is kept sized to the control. When the render session exposes no usable interop, the
/// presenter logs a warning, reports <see cref="GpuInteropAvailable"/> as <see langword="false"/>,
/// and skips presentation without throwing or terminating the application.
/// </para>
/// </remarks>
internal sealed class CompositionSurfacePresenter : Control
{
    private static readonly ILogger _logger = LogManager.Create<CompositionSurfacePresenter>();

    private CompositionDrawingSurface? _surface;
    private ICompositionGpuInterop? _interop;
    private CompositionSurfaceVisual? _visual;
    private Task? _initializeTask;

    // Imported GPU images cached by their platform handle. Importing a shared texture into the
    // compositor is expensive (it opens the shared handle and creates GPU resources), so each buffer
    // is imported once and reused. With a multi-buffered bridge the presenter sees several distinct
    // handles rotating frame to frame, so one entry is kept per buffer. The whole cache is dropped
    // when the image size/format changes (a resize), because every buffer then has a new handle.
    private readonly Dictionary<nint, ICompositionImportedGpuImage> _importedImages = new();
    private uint _importedWidth;
    private uint _importedHeight;
    private Format _importedFormat;

    /// <summary>
    /// Indicates whether the Avalonia render session exposed a usable <see cref="ICompositionGpuInterop"/>.
    /// When <see langword="false"/>, presentation is skipped rather than throwing or terminating the
    /// application.
    /// </summary>
    public bool GpuInteropAvailable => _interop is not null;

    /// <summary>
    /// Whether the compositor can import a Windows D3D11 shared NT-handle texture and synchronize it
    /// with a keyed mutex. False on non-Windows render sessions and when the compositor backend does
    /// not expose the required capabilities.
    /// </summary>
    internal bool SupportsWindowsKeyedMutex { get; private set; }

    /// <summary>
    /// Begins the composition handshake once the control is attached to the visual tree and the
    /// compositor is available.
    /// </summary>
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _initializeTask = InitializeCompositionAsync();
    }

    /// <summary>
    /// Obtains the compositor for this element, creates the drawing surface and surface visual, wires
    /// the visual as the element's child visual, and attempts to acquire the GPU interop handshake.
    /// </summary>
    private async Task InitializeCompositionAsync()
    {
        // Fail closed: a re-attach must not inherit the capability advertised by a previous
        // composition session.
        SupportsWindowsKeyedMutex = false;

        Compositor? compositor = ElementComposition.GetElementVisual(this)?.Compositor;
        if (compositor is null)
        {
            return;
        }

        _surface = compositor.CreateDrawingSurface();
        _visual = compositor.CreateSurfaceVisual();
        _visual.Surface = _surface;

        // The engine renders the shared image with the opposite vertical origin to what the Avalonia
        // compositor samples when it draws the imported image, so the surface would appear upside
        // down. Mirror the surface visual on the Y axis (about its vertical centre, set per-size in
        // UpdateVisualSize) to correct the orientation. This is platform-neutral: both the Windows
        // shared-texture bridge and the Linux external-memory bridge feed the same compositor.
        _visual.Scale = new Vector3D(1, -1, 1);

        UpdateVisualSize();
        ElementComposition.SetElementChildVisual(this, _visual);

        // May return null when the current Avalonia render session has no GPU interop backend.
        ICompositionGpuInterop? interop = await compositor.TryGetCompositionGpuInterop();
        ApplyGpuInterop(interop, OperatingSystem.IsWindows());
    }

    /// <summary>
    /// Validates and records the acquired GPU interop handle for the current platform.
    /// <para>
    /// On Windows, both the Vulkan keyed-mutex path and the D3D11 UI-thread handoff require
    /// compositor support for <c>D3D11TextureNtHandle</c> with
    /// <see cref="CompositionGpuImportedImageSynchronizationCapabilities.KeyedMutex"/>. When those
    /// capabilities are absent or cannot be queried, GPU interop is marked unavailable for this
    /// session so presentation is skipped instead of failing repeatedly and triggering output
    /// recreation.
    /// </para>
    /// </summary>
    internal void ApplyGpuInterop(ICompositionGpuInterop? interop, bool isWindows)
    {
        SupportsWindowsKeyedMutex = false;
        _interop = null;

        if (interop is null)
        {
            // GPU interop is unavailable in this render session. Log the condition and continue;
            // PresentAsync will skip frame presentation without throwing or terminating the app.
            _logger.LogWarning(
                "Composition GPU interop is unavailable in the current Avalonia render session; "
                    + "engine frame presentation will be skipped."
            );
            return;
        }

        if (isWindows)
        {
            bool supportsKeyedMutex;
            try
            {
                supportsKeyedMutex = SupportsKeyedMutex(interop);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "Failed to query Avalonia compositor D3D11 NT-handle keyed-mutex capabilities; "
                        + "engine frame presentation will be skipped."
                );
                return;
            }

            if (!supportsKeyedMutex)
            {
                _logger.LogWarning(
                    "Avalonia compositor does not support D3D11 NT-handle keyed-mutex interop; "
                        + "engine frame presentation will be skipped."
                );
                return;
            }

            SupportsWindowsKeyedMutex = true;
            _logger.LogInformation(
                "Avalonia compositor D3D11 NT-handle keyed-mutex support: {Supported}.",
                SupportsWindowsKeyedMutex
            );
        }

        _interop = interop;
    }

    private static bool SupportsKeyedMutex(ICompositionGpuInterop interop)
    {
        string handleType = WindowsSharedTextureBridge.D3D11TextureNtHandleType;
        bool supportsHandleType = false;
        foreach (string supportedType in interop.SupportedImageHandleTypes)
        {
            if (string.Equals(supportedType, handleType, StringComparison.Ordinal))
            {
                supportsHandleType = true;
                break;
            }
        }

        if (!supportsHandleType)
        {
            return false;
        }

        CompositionGpuImportedImageSynchronizationCapabilities capabilities =
            interop.GetSynchronizationCapabilities(handleType);
        return (capabilities & CompositionGpuImportedImageSynchronizationCapabilities.KeyedMutex) != 0;
    }

    /// <summary>
    /// Ensures composition initialization has completed and GPU interop is available. Safe to call
    /// repeatedly; a failed initialization is logged and reported as unavailable.
    /// </summary>
    /// <returns><see langword="true"/> when a frame can be presented; otherwise <see langword="false"/>.</returns>
    public async Task<bool> EnsureReadyAsync()
    {
        Task? initializeTask = _initializeTask;
        if (initializeTask is not null)
        {
            try
            {
                await initializeTask;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Composition initialization failed; presentation is unavailable.");
            }
            finally
            {
                if (ReferenceEquals(_initializeTask, initializeTask))
                {
                    _initializeTask = null;
                }
            }
        }

        return _interop is not null && _surface is not null;
    }

    /// <summary>
    /// Imports the described shared engine image through <see cref="ICompositionGpuInterop"/> and
    /// updates the composition drawing surface with it, keeping the surface visual sized to the control.
    /// When GPU interop is unavailable, or the described image has a zero dimension, presentation is
    /// skipped without throwing.
    /// </summary>
    /// <param name="image">The platform-neutral description of the shared engine output image.</param>
    /// <param name="sync">The synchronization step used to update the surface (keyed mutex on Windows, semaphore on Linux).</param>
    /// <returns><see langword="true"/> when the frame was presented; otherwise <see langword="false"/>.</returns>
    public async Task<bool> PresentAsync(SharedImageDescription image, ISurfaceUpdateSync sync)
    {
        ArgumentNullException.ThrowIfNull(image);
        ArgumentNullException.ThrowIfNull(sync);

        if (!await EnsureReadyAsync())
        {
            return false;
        }

        if (image.Width == 0 || image.Height == 0)
        {
            return false;
        }

        CompositionDrawingSurface? surface = _surface;
        if (surface is null)
        {
            return false;
        }

        // Reuse the previously imported image while the shared texture is unchanged; only re-import on
        // the first frame or after a resize. Re-importing every frame is a major cost and pipeline
        // stall, and was the main source of poor performance.
        ICompositionImportedGpuImage imported = GetOrImportImage(image);

        UpdateVisualSize();

        // Update the surface with the freshly written frame; the sync abstraction performs the
        // platform wait/signal (keyed-mutex acquire/release on Windows, semaphore wait/signal on Linux).
        // Adapter mismatches are diagnosed when the image is imported; update failures can also be
        // timeouts, cancellation, or device loss, so do not relabel every exception as a LUID issue.
        await sync.UpdateAsync(surface, imported);

        return true;
    }

    /// <summary>
    /// Returns the imported GPU image for the given description, importing it only when the shared
    /// image has changed since the last import (first frame or resize). The imported image is cached
    /// and reused across frames because importing is expensive; the per-frame surface update
    /// re-synchronizes the same imported image via the keyed mutex / semaphores.
    /// </summary>
    private ICompositionImportedGpuImage GetOrImportImage(SharedImageDescription image)
    {
        // A size/format change means every buffer's handle is stale (the bridge recreated them on
        // resize), so drop the whole cache and re-import lazily.
        if (
            image.Width != _importedWidth
            || image.Height != _importedHeight
            || image.Format != _importedFormat
        )
        {
            ClearImportedImages();
            _importedWidth = image.Width;
            _importedHeight = image.Height;
            _importedFormat = image.Format;
        }

        nint key = image.NtHandle != nint.Zero ? image.NtHandle : image.MemoryFd;
        if (_importedImages.TryGetValue(key, out ICompositionImportedGpuImage? existing))
        {
            return existing;
        }

        var properties = new PlatformGraphicsExternalImageProperties
        {
            Width = (int)image.Width,
            Height = (int)image.Height,
            Format = MapFormat(image.Format),
            MemorySize = image.MemorySize,
        };

        ICompositionImportedGpuImage imported = ImportImage(image, key, properties);
        _importedImages[key] = imported;
        return imported;
    }

    /// <summary>
    /// Imports the shared image through <see cref="ICompositionGpuInterop"/>. On the Linux
    /// external-memory path the bridge owns and closes the ORIGINAL exported memory fd, so the
    /// compositor is handed a <see cref="PosixFileDescriptor.Dup"/> of it (a <see cref="SafeFileHandle"/>
    /// Avalonia takes ownership of on a successful import); this prevents the bridge and the compositor
    /// from double-closing the same descriptor. On the Windows shared-NT-handle path the handle is
    /// passed through unchanged.
    /// </summary>
    private ICompositionImportedGpuImage ImportImage(
        SharedImageDescription image,
        nint key,
        PlatformGraphicsExternalImageProperties properties
    )
    {
        if (image.NtHandle == nint.Zero && OperatingSystem.IsLinux())
        {
            SafeFileHandle dup = PosixFileDescriptor.Dup(image.MemoryFd);
            try
            {
                ICompositionImportedGpuImage imported = _interop!.ImportImage(
                    new PlatformHandle(dup.DangerousGetHandle(), image.ExternalHandleType),
                    properties
                );

                // The import succeeded, so the compositor now owns the duplicate; relinquish it from
                // the SafeFileHandle so disposal does not close the fd out from under the compositor.
                dup.SetHandleAsInvalid();
                return imported;
            }
            catch
            {
                // The import failed, so the caller owns the duplicate; close it.
                dup.Dispose();
                throw;
            }
        }

        var platformHandle = new PlatformHandle(key, image.ExternalHandleType);
        try
        {
            return _interop!.ImportImage(platformHandle, properties);
        }
        catch (Exception ex) when (OperatingSystem.IsWindows())
        {
            throw new InvalidOperationException(
                "Importing the D3D11 shared texture into the Avalonia compositor failed. The "
                    + "compositor and the engine must use the same GPU adapter. Create the Vulkan "
                    + "context with RequiredDeviceLuid = D3D9AdapterInfo.GetAdapterLuid().",
                ex
            );
        }
    }

    /// <summary>Disposes and clears every cached imported image.</summary>
    private void ClearImportedImages()
    {
        if (_importedImages.Count == 0)
        {
            return;
        }

        var toDispose = new List<ICompositionImportedGpuImage>(_importedImages.Values);
        _importedImages.Clear();
        foreach (ICompositionImportedGpuImage imported in toDispose)
        {
            _ = DisposeImportedAsync(imported);
        }
    }

    /// <summary>
    /// Releases the most recently imported GPU image, which references the current engine output.
    /// Idempotent and safe to call from the UI thread during engine reassignment or teardown. The
    /// composition surface and visual are left intact so presentation can resume after a new engine
    /// output is imported. The imported image is disposed asynchronously (fire-and-forget) because
    /// composition GPU resources expose only <see cref="IAsyncDisposable"/>; failures are logged and
    /// swallowed so teardown never throws.
    /// </summary>
    public void ReleaseImportedImage()
    {
        ClearImportedImages();

        // Reset the cached size/format so the next PresentAsync re-imports the (new) shared images.
        _importedWidth = 0;
        _importedHeight = 0;
        _importedFormat = default;
    }

    /// <summary>
    /// Tears down every interop resource this presenter created: the most recently imported GPU image
    /// and the composition child visual/surface. Idempotent and safe to call from the UI thread during
    /// unload or disposal; after it runs, <see cref="PresentAsync"/> becomes a no-op because the
    /// surface and interop are cleared.
    /// </summary>
    public void Cleanup()
    {
        ReleaseImportedImage();

        // Detach the surface visual from this element so no composition work references it after
        // teardown, then drop the surface/interop so PresentAsync short-circuits.
        if (_visual is not null)
        {
            ElementComposition.SetElementChildVisual(this, null);
            _visual = null;
        }

        _surface = null;
        _interop = null;
        SupportsWindowsKeyedMutex = false;
    }

    /// <summary>Disposes an imported composition image, logging and swallowing any failure.</summary>
    private static async Task DisposeImportedAsync(ICompositionImportedGpuImage imported)
    {
        try
        {
            await imported.DisposeAsync();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to dispose imported composition image during teardown.");
        }
    }

    /// <summary>Keeps the surface visual sized to the control whenever the layout arranges it.</summary>
    protected override Size ArrangeOverride(Size finalSize)
    {
        Size result = base.ArrangeOverride(finalSize);
        UpdateVisualSize(result);
        return result;
    }

    /// <summary>Keeps the composition surface visual sized to the control's rendered bounds.</summary>
    private void UpdateVisualSize() => UpdateVisualSize(Bounds.Size);

    /// <summary>Keeps the composition surface visual sized to the supplied dimensions.</summary>
    private void UpdateVisualSize(Size size)
    {
        if (_visual is not null)
        {
            _visual.Size = new Vector(size.Width, size.Height);
            // Keep the Y-flip (set in InitializeCompositionAsync) pivoting about the current centre
            // so the mirrored surface stays in place as the control resizes.
            _visual.CenterPoint = new Vector3D(size.Width / 2.0, size.Height / 2.0, 0);
        }
    }

    /// <summary>Maps the engine pixel format onto the Avalonia external-image format.</summary>
    private static PlatformGraphicsExternalImageFormat MapFormat(Format format) =>
        format switch
        {
            Format.BGRA_UN8 or Format.BGRA_SRGB8 =>
                PlatformGraphicsExternalImageFormat.B8G8R8A8UNorm,
            _ => PlatformGraphicsExternalImageFormat.R8G8B8A8UNorm,
        };
}
