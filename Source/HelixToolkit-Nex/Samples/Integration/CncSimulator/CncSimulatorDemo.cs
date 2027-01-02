using System.Diagnostics;
using System.Numerics;
using HelixToolkit.Nex;
using HelixToolkit.Nex.Engine;
using HelixToolkit.Nex.Engine.CameraControllers;
using HelixToolkit.Nex.Engine.Cameras;
using HelixToolkit.Nex.Graphics;
using HelixToolkit.Nex.ImGui;
using HelixToolkit.Nex.Maths;
using HelixToolkit.Nex.Rendering;
using TextureHandle = HelixToolkit.Nex.Handle<HelixToolkit.Nex.Graphics.Texture>;
using Viewport = HelixToolkit.Nex.ImGui.Viewport;

namespace CncSimulator;

/// <summary>
/// Runs a G-code program on a 3-axis mill. Crater removes the material in the background, ahead of the tool
/// (see <c>StockCutter.cs</c>), and every result is written into the same dynamic geometry.
/// </summary>
/// <param name="context">The graphics context.</param>
/// <param name="programPath">A G-code file to start with, or <see langword="null"/> for the first sample.</param>
internal sealed partial class CncSimulatorDemo(IContext context, string? programPath) : IDisposable
{
    private const string ViewportTextureName = "CncSimulatorViewport";

    /// <summary>Long frames, for example while the window is moved, must not make the tool jump.</summary>
    private const float MaxFrameSeconds = 0.1f;

    private readonly Camera _camera = new PerspectiveCamera
    {
        Position = new Vector3(-70f, 110f, 165f),
        Target = new Vector3(0f, -5f, 0f),
        NearPlane = 1f,
        FarPlane = 3000f,
    };

    private readonly Framebuffer _imGuiFramebuffer = new();
    private readonly RenderPass _imGuiPass = new();
    private readonly Dependencies _imGuiDeps = new();

    private string[] _programPaths = [];

    private Engine? _engine;
    private RenderContext? _renderContext;
    private WorldDataProvider? _worldDataProvider;
    private ImGuiRenderer? _imGuiRenderer;
    private OrbitCameraController? _orbitController;
    private Viewport? _viewport;

    private GCodeProgram? _program;
    private StockCutter? _cutter;
    private Task _oldCutters = Task.CompletedTask;
    private Machine? _machine;
    private string? _error;

    private Size _viewportSize = new(1, 1);
    private long _lastTimestamp = Stopwatch.GetTimestamp();
    private bool _isRunning = true;
    private bool _stopAtCrash = true;
    private float _speed = 4f;
    private bool _disposed;

    /// <summary>Exposes the ImGui renderer so the host can forward the display scale.</summary>
    public ImGuiRenderer? ImGui => _imGuiRenderer;

    public void Initialize(int width, int height)
    {
        _viewportSize = new Size(Math.Max(1, width), Math.Max(1, height));

        _engine = EngineBuilder
            .Create(context)
            .WithDefaultNodes()
            .WithShadowMap()
            .WithSMAA()
            .RenderToCustomTarget(GraphicsSettings.IntermediateTargetFormat)
            .Build();

        _renderContext = _engine.CreateRenderContext();
        _renderContext.Initialize();
        _renderContext.ShadowMap.MaxDistance = 700f;
        _renderContext.ResourceSet.AddTexture(
            ViewportTextureName,
            res =>
                res.Context.Context.CreateRenderTarget2D(
                    GraphicsSettings.IntermediateTargetFormat,
                    (uint)res.Context.WindowSize.Width,
                    (uint)res.Context.WindowSize.Height,
                    debugName: ViewportTextureName
                )
        );

        _worldDataProvider = _engine.CreateWorldDataProvider();
        _worldDataProvider.Initialize();
        BuildScene();

        _programPaths = Directory.GetFiles(Path.Join(AppContext.BaseDirectory, "Programs"), "*.nc");
        Array.Sort(_programPaths, StringComparer.OrdinalIgnoreCase);
        if (programPath is not null)
        {
            var path = Path.GetFullPath(programPath);
            _programPaths = [path, .. _programPaths.Where(other => other != path)];
        }
        Load(_programPaths[0]);

        _orbitController = new OrbitCameraController(_camera);
        _viewport = new Viewport(_renderContext, _orbitController);

        _imGuiRenderer = new ImGuiRenderer(context, new ImGuiConfig());
        _imGuiRenderer.Initialize(context.GetSwapchainFormat());
        _imGuiPass.Colors[0].ClearColor = new Color4(0.1f, 0.1f, 0.1f, 1f);
        _imGuiPass.Colors[0].LoadOp = LoadOp.Clear;
        _imGuiPass.Colors[0].StoreOp = StoreOp.Store;
    }

    private void Load(string path)
    {
        try
        {
            var program = GCodeProgram.Load(path);
            _error = null;
            Start(program);
        }
        catch (Exception exception) when (exception is GCodeException or IOException or UnauthorizedAccessException)
        {
            _error = $"{Path.GetFileName(path)}: {exception.Message}";
        }
    }

    /// <summary>Puts a new block on the table and starts the program from the beginning.</summary>
    private void Start(GCodeProgram program)
    {
        StopCutter();
        _cutter = new StockCutter(program);
        _machine = new Machine(program, _cutter);
        _program = program;
        _isRunning = true;
        ShowProgram(program);
    }

    /// <summary>Lets the cutter finish its last cut in the background.</summary>
    private void StopCutter()
    {
        if (_cutter is not null)
        {
            _oldCutters = Task.WhenAll(_oldCutters, _cutter.DisposeAsync().AsTask());
            _cutter = null;
        }
    }

    private void UpdateSimulation(float delta)
    {
        if (_cutter is null || _machine is null)
        {
            return;
        }
        if (_isRunning)
        {
            _isRunning = !_machine.Advance(MathF.Min(delta, MaxFrameSeconds), _speed, _stopAtCrash);
        }
        _isRunning &= !_machine.IsFinished;
        if (_cutter.UpdatePreview(_machine.HasEnded ? null : _machine.Move, _machine.Position) is { } stock)
        {
            ShowStock(stock);
        }
        UpdateMachineNodes();
    }

    public void Render(int width, int height)
    {
        if (
            _engine is null
            || _renderContext is null
            || _imGuiRenderer is null
            || width < 1
            || height < 1
        )
        {
            return;
        }

        var now = Stopwatch.GetTimestamp();
        var delta = (float)Stopwatch.GetElapsedTime(_lastTimestamp, now).TotalSeconds;
        _lastTimestamp = now;

        _imGuiRenderer.BeginFrame(new Vector2(width, height));
        DrawGui(
            _renderContext.FinalOutputTexture,
            width / _imGuiRenderer.DisplayScale,
            height / _imGuiRenderer.DisplayScale
        );
        _imGuiRenderer.EndFrame();

        // The viewport reports the mouse in logical pixels, so the size has to fit to them
        _orbitController!.ViewportWidth = _viewportSize.Width / _imGuiRenderer.DisplayScale;
        _orbitController.ViewportHeight = _viewportSize.Height / _imGuiRenderer.DisplayScale;
        _orbitController.Update(delta);
        UpdateSimulation(delta);

        _renderContext.Update(_viewportSize, _camera);

        _engine.BeginFrame();
        var commands = _engine.RenderOffscreen(
            _renderContext,
            _worldDataProvider!,
            ViewportTextureName
        );
        var swapchainTexture = context.GetCurrentSwapchainTexture();
        if (swapchainTexture.Empty)
        {
            // The window is minimized: finish the recorded work without presenting it
            _engine.Submit(commands, TextureHandle.Null);
            return;
        }
        _imGuiFramebuffer.Colors[0].Texture = swapchainTexture;
        using (_imGuiDeps.PushTextureScoped(_renderContext.FinalOutputTexture))
        {
            _imGuiRenderer.Render(commands, _imGuiPass, _imGuiFramebuffer, _imGuiDeps);
            _engine.Submit(commands, swapchainTexture);
        }
    }

    /// <summary>
    /// Keeps a valid size until the ImGui viewport is measured. After that it follows the viewport.
    /// </summary>
    public void Resize(int width, int height)
    {
        if (width > 0 && height > 0 && _viewport is null or { ViewportSize.Width: <= 1 })
        {
            _viewportSize = new Size(width, height);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        StopCutter();
        _oldCutters.GetAwaiter().GetResult();
        _imGuiRenderer?.Dispose();
        _worldDataProvider?.Dispose();
        _renderContext?.Teardown();
        _engine?.Dispose();
    }
}
