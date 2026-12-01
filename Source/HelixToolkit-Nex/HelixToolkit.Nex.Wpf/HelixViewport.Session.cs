using System.Runtime.ExceptionServices;
using HelixToolkit.Nex.Graphics;
using HelixToolkit.Nex.Graphics.Vulkan;
using HelixToolkit.Nex.Interop;
using HelixToolkit.Nex.Interop.DirectX;
using SharpGen.Runtime;
using Vortice.Direct3D11;
using Vortice.Direct3D9;
using Vortice.DXGI;
using Vortice.Vulkan;

namespace HelixToolkit.Nex.Wpf;

/// <summary>
/// Result of copying the Vulkan-rendered NT texture into the D3D9 back buffer.
/// </summary>
internal enum KeyedMutexCopyResult
{
    /// <summary>The copy was queued and completed successfully.</summary>
    Success,

    /// <summary>The D3D11 keyed mutex could not be acquired before the timeout.</summary>
    Timeout,

    /// <summary>The D3D11 keyed mutex was abandoned; the session resources must be recreated.</summary>
    Abandoned,
}

/// <summary>
/// Owns the native resources used by one loaded viewport surface.
/// </summary>
internal sealed class ViewportSession : IDisposable
{
    private IDirect3DTexture9? _backBuffer;
    private IDirect3DSurface9? _surface;
    private D3D11DeviceManager? _d3d11Manager;
    private ID3D11Texture2D? _copyTarget;
    private ID3D11Query? _copyCompletionQuery;
    private SharedTextureResult? _sharedTexture;
    private ImportedVulkanTexture? _importedTexture;
    private nint _sharedHandle;
    private bool _disposed;

    private ViewportSession() { }

    /// <summary>
    /// Gets the D3D9 surface used as the <see cref="System.Windows.Interop.D3DImage"/> back buffer.
    /// </summary>
    public nint SurfacePointer => (nint)_surface!;

    /// <summary>
    /// Gets the imported Vulkan render target.
    /// </summary>
    public ImportedVulkanTexture ImportedTexture => _importedTexture!;

    /// <summary>
    /// Gets whether the Vulkan render target must be copied into the D3D9 back buffer after each
    /// frame. This is the fallback for adapters (notably Intel integrated GPUs) that cannot import
    /// a D3D9 KMT handle into Vulkan.
    /// </summary>
    public bool RequiresCopy => _copyTarget is not null;

    /// <summary>
    /// Copies the rendered NT-handle texture into the D3D9-opened back buffer. Only valid when
    /// <see cref="RequiresCopy"/> is <c>true</c>.
    /// </summary>
    /// <remarks>
    /// The NT texture is created with <c>SharedKeyedMutex</c> because Intel requires the flag.
    /// The caller waits for the engine to go idle before invoking this method, so all Vulkan
    /// writes have completed before the D3D11 copy starts. The D3D11 device acquires key 0 around
    /// <c>CopyResource</c> because this is a D3D11 keyed-mutex resource; Vulkan does not acquire
    /// the mutex, and the keyed-mutex handshake is not used to order the two APIs. The copy is
    /// asynchronous, so this method also inserts a D3D11 event query and waits for it before the
    /// back buffer is presented or the source texture is reused.
    /// </remarks>
    /// <returns>
    /// The copy result; callers skip timed-out frames and recreate abandoned or failed sessions.
    /// </returns>
    public KeyedMutexCopyResult CopyToBackBuffer()
    {
        if (
            _copyTarget is null
            || _copyCompletionQuery is null
            || _sharedTexture is null
            || _d3d11Manager is null
        )
        {
            return KeyedMutexCopyResult.Success;
        }

        using IDXGIKeyedMutex keyedMutex = _sharedTexture.Texture.QueryInterface<IDXGIKeyedMutex>();
        int acquireResult = KeyedMutexInterop.AcquireSync(keyedMutex, 0, 100);
        if (acquireResult == KeyedMutexInterop.WaitTimeoutHResult)
        {
            return KeyedMutexCopyResult.Timeout;
        }

        if (acquireResult == KeyedMutexInterop.WaitAbandonedHResult)
        {
            return KeyedMutexCopyResult.Abandoned;
        }

        KeyedMutexInterop.ThrowIfNotOk(acquireResult);
        Exception? copyError = null;
        int releaseResult = 0;
        try
        {
            ID3D11DeviceContext context = _d3d11Manager.DeviceContext;
            context.CopyResource(_copyTarget, _sharedTexture.Texture);
            context.End(_copyCompletionQuery);
            context.Flush();

            var timeout = System.Diagnostics.Stopwatch.StartNew();
            while (true)
            {
                Result queryResult = context.GetData(
                    _copyCompletionQuery,
                    IntPtr.Zero,
                    0u,
                    AsyncGetDataFlags.None
                );
                if (queryResult == Result.Ok)
                {
                    break;
                }

                if (queryResult != Result.False)
                {
                    queryResult.CheckError();
                }

                if (timeout.ElapsedMilliseconds > 1000)
                {
                    throw new TimeoutException(
                        "Timed out waiting for the D3D11 copy into the D3D9 back buffer to complete."
                    );
                }

                Thread.SpinWait(100);
            }
        }
        catch (Exception error)
        {
            copyError = error;
        }
        finally
        {
            releaseResult = KeyedMutexInterop.ReleaseSync(keyedMutex, 0);
        }

        if (copyError is not null)
        {
            // Do not let a secondary release failure hide the copy failure that caused it. The
            // caller will recreate the session because the back buffer/mutex state is unknown.
            if (releaseResult < 0)
            {
                System.Diagnostics.Trace.TraceError(
                    "Releasing the D3D11 keyed mutex failed after a copy error: HRESULT 0x{0:X8}.",
                    releaseResult
                );
            }

            ExceptionDispatchInfo.Capture(copyError).Throw();
        }

        KeyedMutexInterop.ThrowIfNotOk(releaseResult);
        return KeyedMutexCopyResult.Success;
    }

    /// <summary>
    /// Creates a fully initialized viewport session.
    /// </summary>
    /// <param name="context">The Vulkan context importing the shared texture.</param>
    /// <param name="d3d9Manager">The D3D9 device manager owning the shared back buffer.</param>
    /// <param name="d3d11Manager">The D3D11 device manager opening the shared texture.</param>
    /// <param name="width">The surface width.</param>
    /// <param name="height">The surface height.</param>
    /// <returns>A complete loaded-surface session.</returns>
    public static ViewportSession Create(
        IContext context,
        D3D9DeviceManager d3d9Manager,
        D3D11DeviceManager d3d11Manager,
        uint width,
        uint height
    )
    {
        var session = new ViewportSession();
        try
        {
            session.Initialize(context, d3d9Manager, d3d11Manager, width, height);
            return session;
        }
        catch (Exception error)
        {
            try
            {
                session.Dispose();
            }
            catch (Exception cleanupError)
            {
                throw new AggregateException(
                    "Viewport session creation and cleanup both failed.",
                    error,
                    cleanupError
                );
            }

            throw;
        }
    }

    /// <summary>
    /// Acquires the native resources in the same order as the original viewport.
    /// </summary>
    private void Initialize(
        IContext context,
        D3D9DeviceManager d3d9Manager,
        D3D11DeviceManager d3d11Manager,
        uint width,
        uint height
    )
    {
        // The D3D9, D3D11, and Vulkan devices must all be on the same adapter. Validate this
        // before creating any shared resources so a misconfigured engine produces a clear error
        // instead of an E_INVALIDARG from OpenSharedResource or a Vulkan import failure.
        if (!LuidUtils.Matches(d3d9Manager.AdapterLuid, d3d11Manager.AdapterLuid))
        {
            throw new InvalidOperationException(
                $"The D3D9 adapter LUID '{Convert.ToHexString(d3d9Manager.AdapterLuid)}' does not "
                    + $"match the D3D11 adapter LUID '{Convert.ToHexString(d3d11Manager.AdapterLuid)}'. "
                    + "Create the D3D11 device with D3D9AdapterInfo.GetAdapterLuid()."
            );
        }

        byte[]? engineLuid = VulkanContextInterop.GetPhysicalDeviceLuid(context);
        if (
            engineLuid is not null
            && !LuidUtils.Matches(engineLuid, d3d11Manager.AdapterLuid)
        )
        {
            throw new InvalidOperationException(
                $"The Vulkan device LUID '{Convert.ToHexString(engineLuid)}' does not match the "
                    + $"D3D9 adapter LUID '{Convert.ToHexString(d3d11Manager.AdapterLuid)}'. "
                    + "Create the Vulkan context with RequiredDeviceLuid = D3D9AdapterInfo.GetAdapterLuid()."
            );
        }

        // 1. Prefer the zero-copy D3D9 KMT path when the Vulkan driver supports importing a
        //    KMT handle for this format. Intel integrated GPUs reject KMT imports, so use an
        //    NT-handle render target and copy it into the D3D9 back buffer each frame.
        bool supportsKmt = VulkanExternalMemoryImporter.IsHandleTypeSupported(
            context,
            VkExternalMemoryHandleTypeFlags.D3D11TextureKMT,
            VkFormat.B8G8R8A8Unorm
        );

        // The fallback copies with CopyResource, which requires identical D3D11 formats.
        // X8R8G8B8 opens as B8G8R8X8, so use A8R8G8B8 for the copy path to match the
        // B8G8R8A8 NT-handle texture.
        var d3d9Format = supportsKmt
            ? Vortice.Direct3D9.Format.X8R8G8B8
            : Vortice.Direct3D9.Format.A8R8G8B8;

        // 2. D3D9 shared back buffer.
        _backBuffer = d3d9Manager.Device.CreateTexture(
            width,
            height,
            1u,
            Vortice.Direct3D9.Usage.RenderTarget,
            d3d9Format,
            Pool.Default,
            ref _sharedHandle
        );

        // 3. Surface level 0 for D3DImage.SetBackBuffer
        _surface = _backBuffer.GetSurfaceLevel(0u);
        _d3d11Manager = d3d11Manager;

        if (supportsKmt)
        {
            _sharedTexture = SharedTextureFactory.CreateForWpf(
                d3d11Manager,
                _sharedHandle
            );
            _importedTexture = VulkanExternalMemoryImporter.Import(
                context,
                _sharedTexture.SharedHandle,
                VkExternalMemoryHandleTypeFlags.D3D11TextureKMT,
                VkFormat.B8G8R8A8Unorm,
                width,
                height
            );
        }
        else
        {
            // The D3D11 device must still be on the same adapter as D3D9 so the back buffer
            // can be opened and used as the CopyResource destination.
            _copyTarget = SharedTextureFactory.OpenSharedTexture(
                d3d11Manager,
                _sharedHandle
            );
            _sharedTexture = SharedTextureFactory.CreateSharedNtTexture(
                d3d11Manager,
                width,
                height,
                Vortice.DXGI.Format.B8G8R8A8_UNorm
            );
            _copyCompletionQuery = d3d11Manager.Device.CreateQuery(
                new QueryDescription(Vortice.Direct3D11.QueryType.Event, QueryFlags.None)
            );
            _importedTexture = VulkanExternalMemoryImporter.Import(
                context,
                _sharedTexture.SharedHandle,
                VkExternalMemoryHandleTypeFlags.D3D11Texture,
                VkFormat.B8G8R8A8Unorm,
                width,
                height
            );
        }
    }

    /// <summary>
    /// Releases every resource owned by this loaded-surface session.
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        var failures = new List<Exception>();
        TryDispose(ref _importedTexture, failures);
        TryDispose(ref _sharedTexture, failures);
        TryDispose(ref _copyCompletionQuery, failures);
        TryDispose(ref _copyTarget, failures);
        TryDispose(ref _surface, failures);
        TryDispose(ref _backBuffer, failures);
        _d3d11Manager = null;
        _sharedHandle = 0;

        if (failures.Count > 0)
        {
            throw new AggregateException(
                "One or more viewport session resources could not be released.",
                failures
            );
        }
    }

    /// <summary>
    /// Attempts one resource disposal and records its failure.
    /// </summary>
    private static void TryDispose<T>(ref T? resource, List<Exception> failures)
        where T : class, IDisposable
    {
        if (resource is null)
        {
            return;
        }

        try
        {
            resource.Dispose();
        }
        catch (Exception error)
        {
            failures.Add(error);
        }
        finally
        {
            resource = null;
        }
    }
}
