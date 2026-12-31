using System.ComponentModel;
using System.Numerics;
using System.Runtime.InteropServices;
using HelixToolkit.Nex.Engine;
using HelixToolkit.Nex.Engine.CameraControllers;
using HelixToolkit.Nex.Engine.Cameras;
using HelixToolkit.Nex.Graphics;
using HelixToolkit.Nex.Graphics.Vulkan;
using HelixToolkit.Nex.Interop;
using HelixToolkit.Nex.Interop.DirectX;
using HelixToolkit.Nex.Rendering;
using HelixToolkit.Nex.Rendering.PostEffects;
using HelixToolkit.Nex.Rendering.RenderNodes;
using HelixToolkit.Nex.Scene;
using SceneSamples;
using Format = HelixToolkit.Nex.Graphics.Format;

namespace AvaloniaInterop;

/// <summary>
/// <see cref="IViewportClient"/> that owns a <see cref="Camera"/> and delegates per-frame camera
/// manipulation to an optional callback. Modeled on the <c>InteropShared</c> sample's
/// <c>DelegateViewportClient</c>, but kept local to this project so the sample stays cross-platform
/// (the shared <c>InteropShared</c> project is <c>net10.0-windows</c> and cannot be referenced from
/// the Linux build of this app).
/// </summary>
internal sealed class DelegateViewportClient : IViewportClient
{
    private readonly MainViewModel _owner;
    private readonly Action<DelegateViewportClient, float>? _onUpdate;

    /// <summary>The camera owned by this viewport client.</summary>
    public Camera Camera { get; }

    /// <inheritdoc />
    public IRenderDataProvider? DataProvider => _owner.WorldDataProvider;

    /// <param name="owner">The owning view model (provides the shared data provider and scene tick).</param>
    /// <param name="camera">The camera this client controls.</param>
    /// <param name="onUpdate">Optional per-frame callback invoked before the camera is applied.</param>
    public DelegateViewportClient(
        MainViewModel owner,
        Camera camera,
        Action<DelegateViewportClient, float>? onUpdate = null
    )
    {
        _owner = owner;
        Camera = camera;
        _onUpdate = onUpdate;
    }

    /// <inheritdoc />
    public ICameraParamsProvider Update(RenderContext context, float deltaTime)
    {
        _owner.TickSceneOnce(deltaTime);

        if (context.WindowSize.Width <= 0 || context.WindowSize.Height <= 0)
        {
            return Camera;
        }

        _onUpdate?.Invoke(this, deltaTime);
        return Camera;
    }
}

/// <summary>
/// View model for the Avalonia interop sample. Builds an externally-owned <see cref="Engine"/> on a
/// headless Vulkan context configured for the current platform (Windows: D3D11 shared-texture external
/// memory; Linux: external-memory-fd), a <see cref="SceneSamples"/> scene, an
/// <see cref="OrbitCameraController"/>, and a <see cref="DelegateViewportClient"/> for each of the two
/// viewports. These are bound onto the <c>HelixViewport</c>s in <c>MainWindow.axaml</c>.
/// </summary>
/// <remarks>
/// This mirrors the <c>InteropShared</c> <c>MainViewModel</c> but is a local, cross-platform copy:
/// the platform-specific engine configuration is selected at runtime with
/// <see cref="OperatingSystem.IsWindows"/>. The DirectX interop assembly is referenced on every host
/// so a binary built on Linux or macOS can still use the Windows shared-texture path at runtime.
/// </remarks>
public sealed class MainViewModel : INotifyPropertyChanged, IDisposable
{
    /// <inheritdoc />
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>The externally-owned engine. Never disposed by the viewport control.</summary>
    public Engine? Engine => _engine;

    /// <summary>Viewport client for the orbiting fly-through camera.</summary>
    public IViewportClient FlyClient { get; }

    /// <summary>Viewport client for the overhead camera.</summary>
    public IViewportClient OverheadClient { get; }

    /// <summary>Camera controller for the fly-through viewport.</summary>
    public ICameraController FlyCameraController { get; }

    /// <summary>Camera controller for the overhead viewport.</summary>
    public ICameraController OverheadCameraController { get; }

    /// <summary>
    /// The displayed frames per second, and how many viewport renders share each of them. The latter is the
    /// number of viewports if they all render at the refresh rate.
    /// </summary>
    public string FrameSharing
    {
        get => _frameSharing;
        private set
        {
            if (_frameSharing == value)
            {
                return;
            }
            _frameSharing = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(FrameSharing)));
        }
    }

    /// <summary>
    /// Whether the on-screen pointer ring overlay is enabled. Bound two-way to the overlay checkbox
    /// and one-way onto the viewport's <c>PointerRingEnabled</c>, so raising change notification here
    /// propagates the toggle to the control.
    /// </summary>
    public bool IsPointerRingEnabled
    {
        get => _isPointerRingEnabled;
        set
        {
            if (_isPointerRingEnabled == value)
            {
                return;
            }
            _isPointerRingEnabled = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsPointerRingEnabled)));
        }
    }

    private bool _isPointerRingEnabled;
    private string _frameSharing = string.Empty;

    internal IRenderDataProvider? WorldDataProvider => _worldDataProvider;

    private readonly IContext? _vulkanContext;
    private readonly Engine? _engine;
    private readonly WorldDataProvider? _worldDataProvider;
    private readonly IScene? _scene;
    private readonly Node? _root;

    // Scene tick guard — only tick once per frame even though each viewport updates its client.
    private ulong _lastTickFrame;

    // Start of the current measurement of FrameSharing
    private FrameInfo _sharingFrame;
    private uint _sharingRenders;
    private bool _disposedValue;

    public MainViewModel()
    {
        if (OperatingSystem.IsWindows())
        {
            // Windows path: build a headless Vulkan context with Win32 external memory. The D3D11
            // shared texture used by the Avalonia bridge follows the Vulkan physical device LUID.
            // Avalonia's compositor normally lives on the display adapter, and an NT-handle texture
            // can only be imported by a compositor on the same adapter, so use the display adapter
            // (D3D9 adapter 0) instead of the adapter with the most dedicated memory. On a hybrid
            // laptop without a MUX switch that is normally the integrated GPU; after a MUX switch
            // it is the discrete GPU. The DirectX interop assembly is referenced on every host, so
            // the runtime Windows branch also works for binaries built on Linux or macOS.
            _vulkanContext = VulkanBuilder.CreateHeadless(
                new VulkanContextConfig
                {
                    EnableExternalMemoryWin32 = true,
                    RequiredDeviceLuid = D3D9AdapterInfo.GetAdapterLuid(),
                    EnableValidation = true,
                }
            );
        }
        else if (OperatingSystem.IsLinux())
        {
            // Linux path: create a headless Vulkan context with external memory FD support so the
            // engine's Vulkan output can be shared into an FD-backed texture.
            _vulkanContext = VulkanBuilder.CreateHeadless(
                new VulkanContextConfig
                {
                    EnableExternalMemoryFd = true,
                    EnableValidation = true,
                }
            );
        }
        else
        {
            throw new PlatformNotSupportedException("This sample only supports Windows and Linux.");
        }

        // Scene + materials (before engine build).
        _scene = new MinecraftScene();
        _scene.RegisterMaterials();

        // Build the engine to render offscreen into the interop target (RGBA_UN8, matching both the
        // Windows shared-texture bridge and the Linux external-memory bridge).
        _engine = EngineBuilder
            .Create(_vulkanContext)
            .WithDefaultNodes(renderToSwapchain: false)
            .WithSMAA()
            .WithBloom()
            .WithFPS()
            .WithPostEffects(effects =>
            {
                effects.AddEffect(new BorderHighlightPostEffect());
                effects.AddEffect(new WireframePostEffect());
            })
            .RenderToCustomTarget(Format.RGBA_UN8)
            .Build();

        // World data + scene.
        _worldDataProvider = _engine.CreateWorldDataProvider();
        _worldDataProvider.Initialize();
        _root = _scene.Build(_vulkanContext, _engine.ResourceManager, _worldDataProvider);

        // Cameras + orbit controllers.
        var center = new Vector3(_scene.WorldSizeX / 2f, 0, _scene.WorldSizeZ / 2f);
        var flyCamera = new PerspectiveCamera
        {
            Position = center + new Vector3(0, 40f, -80f),
            Target = center,
            FarPlane = 1000,
        };

        var overheadCamera = new PerspectiveCamera
        {
            Position = new Vector3(center.X, 50, center.Z),
            Target = center,
            Up = -Vector3.UnitZ,
            FarPlane = 1000,
        };

        FlyCameraController = new OrbitCameraController(flyCamera);
        OverheadCameraController = new OrbitCameraController(overheadCamera);
        FlyClient = new DelegateViewportClient(this, flyCamera);
        OverheadClient = new DelegateViewportClient(this, overheadCamera);
    }

    internal void TickSceneOnce(float deltaTime)
    {
        var frame = _engine!.Frame.Id;
        if (frame == _lastTickFrame)
        {
            return;
        }
        _lastTickFrame = frame;
        UpdateFrameSharing();
        _scene!.Tick(deltaTime);
    }

    /// <summary>
    /// Updates <see cref="FrameSharing"/> once per second. Called on the first render of a frame.
    /// </summary>
    private void UpdateFrameSharing()
    {
        var frame = _engine!.Frame;
        var seconds = (frame.Time - _sharingFrame.Time).TotalSeconds;
        if (_sharingFrame.Id != 0 && seconds < 1)
        {
            return;
        }
        if (_sharingFrame.Id != 0)
        {
            var frames = frame.Id - _sharingFrame.Id;
            var renders = _engine.FrameIndex - _sharingRenders;
            FrameSharing = $"{frames / seconds:F0} frames/s, {(double)renders / frames:F2} viewport renders per frame";
        }
        _sharingFrame = frame;
        _sharingRenders = _engine.FrameIndex;
    }

    private void Dispose(bool disposing)
    {
        if (!_disposedValue)
        {
            if (disposing)
            {
                _worldDataProvider?.Dispose();
                _engine?.Teardown();
                _vulkanContext?.Dispose();
            }
            _disposedValue = true;
        }
    }

    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }
}
