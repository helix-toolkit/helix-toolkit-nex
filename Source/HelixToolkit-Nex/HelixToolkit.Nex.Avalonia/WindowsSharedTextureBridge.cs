using HelixToolkit.Nex.Graphics;
using HelixToolkit.Nex.Graphics.Vulkan;
using HelixToolkit.Nex.Interop;
using HelixToolkit.Nex.Interop.DirectX;
using Microsoft.Extensions.Logging;
using Vortice.DXGI;
using Vortice.Vulkan;
using Format = HelixToolkit.Nex.Graphics.Format;

namespace HelixToolkit.Nex.Avalonia;

/// <summary>
/// Windows implementation of <see cref="IEngineOutputBridge"/>. Shares the engine's offscreen output
/// through a D3D11 shared NT-handle texture (created by
/// <see cref="SharedTextureFactory.CreateForWinUI"/>) that is imported into Vulkan via
/// <see cref="VulkanExternalMemoryImporter"/>, mirroring the WinUI host mechanism. The engine renders
/// into the imported Vulkan image (<see cref="EngineTarget"/>); the same NT handle is later handed to
/// the Avalonia compositor for import, and engine writes/compositor reads are serialized with
/// keyed-mutex synchronization.
/// </summary>
/// <remarks>
/// This type is compiled into the single cross-platform assembly but only functions on Windows: its
/// D3D11 interop resolves at runtime on Windows alone, so callers must guard construction behind
/// <see cref="OperatingSystem.IsWindows"/> (see <c>HelixViewport.Render.cs</c>).
/// <para>
/// The D3D11 device is supplied by the control so all output buffers share one device, created on
/// the engine's Vulkan adapter. This type does not own or dispose that device.
/// </para>
/// </remarks>
internal sealed class WindowsSharedTextureBridge : IEngineOutputBridge
{
    private static readonly ILogger _logger = LogManager.Create<WindowsSharedTextureBridge>();

    /// <summary>
    /// Avalonia known external-image handle-type name for a Windows D3D11 shared NT-handle texture.
    /// Matches <c>KnownPlatformGraphicsExternalImageHandleTypes.D3D11TextureNtHandle</c>; used as a
    /// literal to avoid depending on the (internal) Avalonia constant type.
    /// </summary>
    internal const string D3D11TextureNtHandleType = "D3D11TextureNtHandle";

    // Keyed-mutex key convention (mirrors the WinUI host): the Vulkan write acquires 0 and releases
    // 1; the compositor read acquires 1 and releases 0 so the next Vulkan write can acquire again.
    private const ulong VulkanAcquireKey = 0;
    private const ulong VulkanReleaseKey = 1;
    private const uint CompositionAcquireKey = 1;
    private const uint CompositionReleaseKey = 0;

    /// <summary>Keyed-mutex acquire timeout (ms) used for the fallback UI-thread engine write.</summary>
    // Acquisition runs on the UI thread. A zero timeout makes this a try-acquire: if the
    // compositor still owns the buffer, skip the frame instead of blocking input and layout.
    private const uint KeyedMutexTimeoutMs = 0;

    /// <summary>Keyed-mutex acquire timeout (ms) passed to Vulkan for the engine-sync path.</summary>
    // Must be non-zero: some NVIDIA drivers block indefinitely (or return VK_TIMEOUT immediately)
    // when the timeout is zero, and Vulkan does not define the timeout result for queue submits.
    // See KhronosGroup/Vulkan-Docs#1554.
    private const uint EngineSyncTimeoutMs = 1000;

    /// <summary>The engine Vulkan context the shared texture is imported into.</summary>
    private readonly IContext _context;

    /// <summary>The shared D3D11 device used to create the render-target texture.</summary>
    private readonly D3D11DeviceManager _d3d11Manager;

    /// <summary>
    /// Whether the GPU queue performs the keyed-mutex acquire/release through
    /// <c>VkWin32KeyedMutexAcquireReleaseInfoKHR</c> instead of the CPU handoff.
    /// </summary>
    private readonly bool _useEngineSync;

    /// <summary>The shared D3D11 render-target texture (NT handle + keyed mutex).</summary>
    private SharedTextureResult? _sharedTexture;

    /// <summary>The Vulkan view of the shared texture; its handle is the engine render target.</summary>
    private ImportedVulkanTexture? _importedTexture;

    /// <summary>
    /// The D3D11 keyed mutex of the shared texture, used by the fallback UI-thread handoff. When
    /// <see cref="_useEngineSync"/> is enabled, Vulkan acquires key 0 and releases key 1 on the GPU
    /// queue instead, so this object is left unused by the engine path.
    /// </summary>
    private IDXGIKeyedMutex? _keyedMutex;

    private uint _width;
    private uint _height;
    private bool _disposed;

    /// <summary>
    /// Creates the bridge and its initial shared output resources at the given size.
    /// </summary>
    /// <param name="context">The engine's Vulkan context (must have external-memory-win32 enabled).</param>
    /// <param name="width">Initial output width in pixels; must be greater than zero.</param>
    /// <param name="height">Initial output height in pixels; must be greater than zero.</param>
    /// <param name="d3d11Manager">
    /// The D3D11 device shared by all output buffers. It must be created on the engine's Vulkan
    /// adapter so the shared NT texture can be imported by the compositor.
    /// </param>
    /// <param name="useEngineSync">
    /// Whether the Vulkan queue should acquire/release the keyed mutex. The caller must verify that
    /// <c>VK_KHR_win32_keyed_mutex</c> is enabled; otherwise the bridge uses the D3D11 handoff.
    /// </param>
    public WindowsSharedTextureBridge(
        IContext context,
        uint width,
        uint height,
        D3D11DeviceManager d3d11Manager,
        bool useEngineSync = false
    )
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(d3d11Manager);

        byte[]? engineLuid = VulkanContextInterop.GetPhysicalDeviceLuid(context);
        if (engineLuid is null)
        {
            throw new InvalidOperationException(
                "The Vulkan context does not expose a valid physical-device LUID. The D3D11 "
                    + "shared texture cannot be matched to the compositor adapter."
            );
        }

        if (!LuidUtils.Matches(engineLuid, d3d11Manager.AdapterLuid))
        {
            throw new ArgumentException(
                $"The D3D11 adapter LUID '{Convert.ToHexString(d3d11Manager.AdapterLuid)}' does not "
                    + $"match the Vulkan device LUID '{Convert.ToHexString(engineLuid)}'. "
                    + "Create the D3D11 device on the engine's Vulkan adapter.",
                nameof(d3d11Manager)
            );
        }

        _context = context;
        _d3d11Manager = d3d11Manager;
        _useEngineSync = useEngineSync;

        try
        {
            CreateResources(width, height);
        }
        catch
        {
            ReleaseResources();
            throw;
        }
    }

    /// <inheritdoc />
    public TextureHandle EngineTarget => _importedTexture?.Handle ?? TextureHandle.Null;

    /// <inheritdoc />
    public bool RequiresUiThreadHandoff => !_useEngineSync;

    /// <inheritdoc />
    /// <remarks>
    /// When the control's <c>UseVulkanKeyedMutex</c> option is enabled and the device has
    /// <c>VK_KHR_win32_keyed_mutex</c>, this returns a <see cref="KeyedMutexSyncType.D3D11SharedFence"/>
    /// structure so the Vulkan queue acquires key 0 and releases key 1 after the engine writes
    /// complete. Otherwise the Windows path synchronizes with the D3D11 keyed mutex directly around
    /// the engine submit (see <see cref="AcquireForEngine"/> / <see cref="ReleaseForCompositor"/>),
    /// because the extension may be unavailable.
    /// </remarks>
    public KeyedMutexSyncInfo EngineSyncInfo
    {
        get
        {
            if (!_useEngineSync || _importedTexture is null)
            {
                return default;
            }

            ulong memory = _importedTexture.Memory.Handle;
            return new KeyedMutexSyncInfo
            {
                SyncType = KeyedMutexSyncType.D3D11SharedFence,
                AcquireKey = VulkanAcquireKey,
                AcquireSyncHandle = memory,
                ReleaseKey = VulkanReleaseKey,
                ReleaseSyncHandle = memory,
                Timeout = EngineSyncTimeoutMs,
            };
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// Returns the shared D3D11 texture NT handle (typed as a D3D11 shared texture) for import by
    /// Avalonia's <c>ICompositionGpuInterop</c>.
    /// </remarks>
    public SharedImageDescription CreateImportDescription()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_sharedTexture is null)
        {
            throw new InvalidOperationException(
                "Shared texture resources have not been created; call the constructor or Resize first."
            );
        }

        return new SharedImageDescription
        {
            Width = _width,
            Height = _height,
            Format = Format.RGBA_UN8,
            NtHandle = _sharedTexture.SharedHandle,
            ExternalHandleType = D3D11TextureNtHandleType,
        };
    }

    /// <inheritdoc />
    /// <remarks>
    /// Returns a keyed-mutex surface update that acquires the key released by the engine write and
    /// releases it back so the next engine write can acquire again.
    /// </remarks>
    public ISurfaceUpdateSync CreateSurfaceSync()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return new KeyedMutexSurfaceUpdateSync(CompositionAcquireKey, CompositionReleaseKey);
    }

    /// <inheritdoc />
    public EngineAcquireResult AcquireForEngine()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_useEngineSync || _keyedMutex is null)
        {
            return EngineAcquireResult.Acquired;
        }

        int result = KeyedMutexInterop.AcquireSync(
            _keyedMutex,
            VulkanAcquireKey,
            (int)KeyedMutexTimeoutMs
        );
        if (result == 0)
        {
            return EngineAcquireResult.Acquired;
        }

        if (result == KeyedMutexInterop.WaitTimeoutHResult)
        {
            _logger.LogDebug(
                "The shared output buffer is still owned by the compositor; skipping the frame."
            );
            return EngineAcquireResult.Timeout;
        }

        if (result == KeyedMutexInterop.WaitAbandonedHResult)
        {
            _logger.LogError("The shared output keyed mutex was abandoned; recreating the output resources.");
            return EngineAcquireResult.Abandoned;
        }

        KeyedMutexInterop.ThrowIfNotOk(result);
        return EngineAcquireResult.Acquired;
    }

    /// <inheritdoc />
    public bool ReleaseForCompositor()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_useEngineSync || _keyedMutex is null)
        {
            return true;
        }

        int result = KeyedMutexInterop.ReleaseSync(_keyedMutex, VulkanReleaseKey);
        if (result == 0)
        {
            return true;
        }

        _logger.LogError(
            "Failed to release the shared output keyed mutex to the compositor: HRESULT 0x{Result:X8}.",
            result
        );
        return false;
    }

    /// <inheritdoc />
    public void AbortFrame()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_useEngineSync || _keyedMutex is null)
        {
            return;
        }

        int result = KeyedMutexInterop.ReleaseSync(_keyedMutex, VulkanAcquireKey);
        if (result != 0)
        {
            _logger.LogError(
                "Failed to release the abandoned shared output frame: HRESULT 0x{Result:X8}.",
                result
            );
        }
    }

    /// <inheritdoc />
    public void Resize(uint width, uint height)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (width == 0 || height == 0)
        {
            // Zero-size ticks are skipped by the control; ignore defensively.
            return;
        }

        if (width == _width && height == _height)
        {
            return;
        }

        ReleaseResources();
        CreateResources(width, height);
    }

    /// <inheritdoc />
    /// <remarks>Single-buffered; multi-buffering is provided by <see cref="BufferedEngineOutputBridge"/>.</remarks>
    public void AdvanceFrame()
    {
        // No-op: this bridge owns a single shared texture.
    }

    /// <summary>
    /// Creates the shared D3D11 texture and imports it into Vulkan at the given size, establishing
    /// <see cref="EngineTarget"/>.
    /// </summary>
    private void CreateResources(uint width, uint height)
    {
        if (width == 0 || height == 0)
        {
            return;
        }

        _logger.LogInformation(
            "Creating Windows shared texture bridge resources at {Width}x{Height}.",
            width,
            height
        );

        // 1. Shared D3D11 render target (NT handle + keyed mutex), same as the WinUI host. The
        //    keyed-mutex object is only needed by the fallback UI-thread handoff; in engine-sync
        //    mode Vulkan owns the keys and the compositor uses its own imported keyed mutex.
        _sharedTexture = SharedTextureFactory.CreateForWinUI(_d3d11Manager, width, height);
        if (!_useEngineSync)
        {
            _keyedMutex = _sharedTexture.Texture.QueryInterface<IDXGIKeyedMutex>();
        }

        // 2. Import the shared handle into Vulkan as R8G8B8A8Unorm; the returned handle is the
        //    engine render target.
        _importedTexture = VulkanExternalMemoryImporter.Import(
            _context,
            _sharedTexture.SharedHandle,
            VkExternalMemoryHandleTypeFlags.D3D11Texture,
            VkFormat.R8G8B8A8Unorm,
            width,
            height
        );

        // 3. In the fallback path the D3D11 keyed mutex is acquired before the engine submit and
        //    released after Engine.WaitForLastSubmit(). In engine-sync mode Vulkan performs the
        //    acquire/release on the GPU queue. The compositor acquires key 1 and releases key 0
        //    (see CreateSurfaceSync).
        _width = width;
        _height = height;
    }

    /// <summary>Releases the shared texture and its Vulkan import, leaving the D3D11 device intact.</summary>
    private void ReleaseResources()
    {
        // Wait for the GPU to finish reading/writing before tearing down shared resources.
        _context.Wait(default);

        Disposer.DisposeAndRemove(ref _keyedMutex);
        Disposer.DisposeAndRemove(ref _importedTexture);
        Disposer.DisposeAndRemove(ref _sharedTexture);
        _width = 0;
        _height = 0;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;

        ReleaseResources();
        GC.SuppressFinalize(this);
    }
}
