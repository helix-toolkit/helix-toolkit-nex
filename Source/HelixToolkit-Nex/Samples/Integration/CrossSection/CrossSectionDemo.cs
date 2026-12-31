using System.Diagnostics;
using System.Numerics;
using HelixToolkit.Nex;
using HelixToolkit.Nex.ECS;
using HelixToolkit.Nex.Engine;
using HelixToolkit.Nex.Engine.CameraControllers;
using HelixToolkit.Nex.Engine.Cameras;
using HelixToolkit.Nex.Geometries;
using HelixToolkit.Nex.Graphics;
using HelixToolkit.Nex.ImGui;
using HelixToolkit.Nex.Lights;
using HelixToolkit.Nex.Maths;
using HelixToolkit.Nex.Rendering;
using HelixToolkit.Nex.Rendering.Gizmos;
using HelixToolkit.Nex.Scene;
using TextureHandle = HelixToolkit.Nex.Handle<HelixToolkit.Nex.Graphics.Texture>;
using Viewport = HelixToolkit.Nex.ImGui.Viewport;

namespace CrossSection;

/// <summary>
/// Cuts a bearing assembly with up to three planes, which are dragged with a gizmo or edited in the
/// control panel. The scene (see <c>CrossSectionScene.cs</c>) has the cases that matter for a cut:
/// closed parts, a part with an internal cavity, instanced parts, an open sheet that must not be capped
/// and parts that are left whole.
/// </summary>
internal sealed partial class CrossSectionDemo(IContext context) : IDisposable
{
    private const string ViewportTextureName = "CrossSectionViewport";

    private readonly SectionPlane[] _planes =
    [
        new("Front", Vector3.UnitZ, enabled: true),
        new("Side", -Vector3.UnitX, enabled: false),
        new("Top", -Vector3.UnitY, enabled: false),
    ];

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
    private int _activePlane;

    private Size _viewportSize = new(1, 1);
    private long _lastTimestamp = Stopwatch.GetTimestamp();
    private bool _sweep;
    private float _sweepTime;
    private string _pickInfo = "Click a part or a cut surface.";
    private bool _disposed;

    /// <summary>Exposes the ImGui renderer so the host can forward the display scale.</summary>
    public ImGuiRenderer? ImGui => _imGuiRenderer;

    private CrossSectionConfig Config => _renderContext!.CrossSection;

    public void Initialize(int width, int height)
    {
        _viewportSize = new Size(Math.Max(1, width), Math.Max(1, height));

        // WithCrossSection() adds the node that fills the cuts and gives the depth buffer a stencil aspect.
        _engine = EngineBuilder
            .Create(context)
            .WithDefaultNodes()
            .WithShadowMap()
            .WithCrossSection()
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

        Config.HatchSpacing = 10f;
        Config.HatchColor = new Color4(0.02f, 0.02f, 0.02f, 1f);

        _worldDataProvider = _engine.CreateWorldDataProvider();
        _worldDataProvider.Initialize();
        BuildScene();

        var gizmoNode = new Node(_worldDataProvider.World, "Gizmo");
        _root!.AddChild(gizmoNode);
        if (_gizmos.TryCreateGizmo(CreateGizmoDefinition(), out _gizmo))
        {
            _gizmos.TrySetGizmo(gizmoNode.Entity, _gizmo);
        }
        SelectPlane(0);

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

    private void SelectPlane(int index)
    {
        _activePlane = index;
        _gizmos!.BindTarget(_gizmo, _planes[index]);
    }

    /// <summary>
    /// Passes the enabled planes to the viewport. They are plain per-frame data, so this is cheap.
    /// </summary>
    private void ApplyPlanes()
    {
        Config.SetPlanes([.. _planes.Where(plane => plane.Enabled).Select(plane => plane.ToPlane())]);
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
        if (_sweep && !_gizmos!.IsDragging)
        {
            _sweepTime += delta;
            _planes[_activePlane].Offset = MathF.Sin(_sweepTime) * 2f;
        }
        ApplyPlanes();
        UpdateOutlines();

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

    /// <summary>
    /// Picks the clicked part. A click on a gizmo handle starts a drag instead.
    /// </summary>
    private void Pick(int x, int y) =>
        _engine!.CreatePickingRequest(
            _renderContext!,
            new Vector2(x, y),
            response =>
            {
                if (_gizmos!.IsDragging)
                {
                    return;
                }
                if (!response.TryGetPickingResult(out var hit) || !hit.Entity.Valid)
                {
                    _pickInfo = "Nothing hit.";
                    return;
                }
                var surface =
                    hit.PickGeometryType == PickedGeometryType.CrossSectionCap
                        ? "cut surface"
                        : "outer surface";
                var name = _partNames.GetValueOrDefault(hit.Entity, "Unknown");
                var p = hit.WorldPosition;
                _pickInfo = $"{name}, {surface}\n({p.X:F2}, {p.Y:F2}, {p.Z:F2})";
            },
            routeGizmoPicks: true
        );

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _imGuiRenderer?.Dispose();
        _worldDataProvider?.Dispose();
        _renderContext?.Teardown();
        _engine?.Dispose();
    }
}
