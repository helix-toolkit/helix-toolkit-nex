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
using HelixToolkit.Nex.Rendering.Gizmos;
using HelixToolkit.Nex.Scene;
using TextureHandle = HelixToolkit.Nex.Handle<HelixToolkit.Nex.Graphics.Texture>;
using Viewport = HelixToolkit.Nex.ImGui.Viewport;

namespace CraterCutting;

/// <summary>
/// Cuts a body with a tool that is dragged with a gizmo. Crater computes the new mesh in the background
/// (see <c>MeshCutter.cs</c>), and every result is written into the same dynamic geometry.
/// </summary>
internal sealed partial class CraterCuttingDemo(IContext context) : IDisposable
{
    private const string ViewportTextureName = "CraterCuttingViewport";

    private readonly CuttingTool _tool = new() { Position = new Vector3(-1.2f, 1.1f, -1.2f) };

    private readonly Camera _camera = new PerspectiveCamera
    {
        Position = new Vector3(6f, 5.5f, -13f),
        Target = Vector3.Zero,
        FarPlane = 200f,
    };

    private readonly Framebuffer _imGuiFramebuffer = new();
    private readonly RenderPass _imGuiPass = new();
    private readonly Dependencies _imGuiDeps = new();

    private Engine? _engine;
    private RenderContext? _renderContext;
    private WorldDataProvider? _worldDataProvider;
    private ImGuiRenderer? _imGuiRenderer;
    private OrbitCameraController? _orbitController;
    private Viewport? _viewport;

    private GizmoManager? _gizmos;
    private GizmoInstanceHandle _gizmo = GizmoInstanceHandle.None;
    private GizmoMode _gizmoMode = GizmoMode.Translate;
    private CutOperation _operation = CutOperation.Subtract;
    private CutResult? _result;
    private int _activeTool;
    private bool _showTool = true;

    private Size _viewportSize = new(1, 1);
    private long _lastTimestamp = Stopwatch.GetTimestamp();
    private bool _animate;
    private float _animationTime;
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
        _gizmos = _engine.Gizmos;

        _renderContext = _engine.CreateRenderContext();
        _renderContext.Initialize();
        _renderContext.ShadowMap.MaxDistance = 40f;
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

        var gizmoNode = new Node(_worldDataProvider.World, "Gizmo");
        _root!.AddChild(gizmoNode);
        if (_gizmos.TryCreateGizmo(CreateGizmoDefinition(), out _gizmo))
        {
            _gizmos.TrySetGizmo(gizmoNode.Entity, _gizmo);
        }
        _gizmos.BindTarget(_gizmo, _tool);

        _orbitController = new OrbitCameraController(_camera);
        _viewport = new Viewport(_renderContext, _orbitController) { PickCallback = Pick };

        _imGuiRenderer = new ImGuiRenderer(context, new ImGuiConfig());
        _imGuiRenderer.Initialize(context.GetSwapchainFormat());
        _imGuiPass.Colors[0].ClearColor = new Color4(0.1f, 0.1f, 0.1f, 1f);
        _imGuiPass.Colors[0].LoadOp = LoadOp.Clear;
        _imGuiPass.Colors[0].StoreOp = StoreOp.Store;
    }

    private GizmoDefinition CreateGizmoDefinition() =>
        new(
            _gizmoMode,
            GizmoSpace.Local,
            new GizmoHandleConfiguration(90f, GizmoOcclusionMode.AlwaysOnTop)
        );

    private void SetGizmoMode(GizmoMode mode)
    {
        _gizmoMode = mode;
        _gizmos!.TryUpdateDefinition(_gizmo, CreateGizmoDefinition());
    }

    private void SelectTool(int index)
    {
        _activeTool = index;
        _toolNode!.Geometry = _tools[index].Geometry;
        _cutter!.Invalidate();
    }

    /// <summary>Shows the last cut when it is ready, and starts the next one.</summary>
    private void UpdateCut()
    {
        if (_cutter!.Update(_operation, _tools[_activeTool].Mesh, _tool) is { } result)
        {
            _result?.Dispose();
            _result = result;
            ShowResult(result);
        }
    }

    /// <summary>Makes the current result the body of the next cuts.</summary>
    private void KeepResult()
    {
        if (_result is not { Main.TriangleCount: > 0 } result)
        {
            return;
        }
        _result = null;
        result.Front?.Dispose();
        _front!.Show(null); // It is not a part of the body anymore, even if the next cut fails
        _cutter!.SetBody(result.Main);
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

        _orbitController!.ViewportWidth = _viewportSize.Width;
        _orbitController.ViewportHeight = _viewportSize.Height;
        _orbitController.Update(delta);
        if (_animate && !_gizmos!.IsDragging)
        {
            _animationTime += delta;
            var (sin, cos) = MathF.SinCos(_animationTime);
            _tool.Position = new Vector3(cos * 2f, sin * 0.8f + 0.5f, -1.2f);
            _tool.Rotation = Quaternion.CreateFromYawPitchRoll(0, _animationTime * 0.5f, 0);
            _cutter!.Invalidate();
        }
        UpdateCut();
        UpdateToolNode();

        _renderContext.Update(_viewportSize, _camera);
        _gizmos!.UpdateInstance(_gizmo, _renderContext.CameraParams, _viewportSize);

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

    /// <summary>Starts a drag if a gizmo handle was clicked.</summary>
    private void Pick(int x, int y) =>
        _engine!.CreatePickingRequest(
            _renderContext!,
            new Vector2(x, y),
            static _ => { },
            routeGizmoPicks: true
        );

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _result?.Dispose();
        _cutter?.Dispose();
        foreach (var tool in _tools)
        {
            tool.Mesh.Dispose();
        }
        _imGuiRenderer?.Dispose();
        _worldDataProvider?.Dispose();
        _renderContext?.Teardown();
        _engine?.Dispose();
    }
}
