using System.Diagnostics;
using System.Numerics;
using Demo.Utils;
using HelixToolkit.Nex.Engine.CameraControllers;
using HelixToolkit.Nex.Engine.Cameras;
using HelixToolkit.Nex.Geometries;
using HelixToolkit.Nex.glTF;
using HelixToolkit.Nex.Graphics;
using HelixToolkit.Nex.Graphics.Vulkan;
using HelixToolkit.Nex.ImGui;
using HelixToolkit.Nex.Lights;
using HelixToolkit.Nex.Maths;
using HelixToolkit.Nex.Rendering;
using HelixToolkit.Nex.Rendering.Components;
using HelixToolkit.Nex.Rendering.PostEffects;
using HelixToolkit.Nex.Repository;
using HelixToolkit.Nex.Scene;
using ImGuiNET;
using Microsoft.Extensions.Logging;
using SDL3;
using ApplicationBase = HelixToolkit.Nex.Sample.Application.Application;
using ApplicationConfig = HelixToolkit.Nex.Sample.Application.ApplicationConfig;
using EngineBuilder = HelixToolkit.Nex.Engine.EngineBuilder;
using Gui = ImGuiNET.ImGui;
using NexEngine = HelixToolkit.Nex.Engine.Engine;
using TextureHandle = HelixToolkit.Nex.Handle<HelixToolkit.Nex.Graphics.Texture>;
using WorldDataProvider = HelixToolkit.Nex.Engine.WorldDataProvider;

namespace HelixToolkit.Nex.Sample.GltfImporter;

/// <summary>
/// Camera controllers selectable in the settings panel.
/// </summary>
internal enum CameraControllerMode
{
    /// <summary>Orbits around the model.</summary>
    Orbit,

    /// <summary>Moves freely through the scene with the keyboard.</summary>
    Walkaround,
}

internal class GltfImporterApp : ApplicationBase
{
    private static readonly ILogger _logger = LogManager.Create<GltfImporterApp>();
    private const string ViewportTextureName = "ViewportTexture";

    // Engine infrastructure
    private IContext? _context;
    private NexEngine? _engine;
    private RenderContext? _renderContext;
    private WorldDataProvider? _worldDataProvider;
    private ImGuiRenderer? _imGuiRenderer;
    private Color4 _background = new(0.01f, 0.01f, 0.01f, 1);

    // Camera
    private Camera _camera = new PerspectiveCamera();

    // Perspective vertical field of view, kept across orthographic switches.
    private float _perspectiveFov = MathF.PI / 4;
    private ICameraController? _cameraController;
    private CameraControllerMode _cameraMode = CameraControllerMode.Orbit;

    // UI panels
    private SelectionManager? _selectionManager;
    private SceneTreePanel? _sceneTreePanel;
    private PropertiesPanel? _propertiesPanel;
    private ViewportPanel? _viewportPanel;

    // Application state
    private Node? _currentModelRoot;
    private ResourceManifest? _currentResourceManifest;

    // Animation playback of the current model.
    private IReadOnlyList<AnimationClip> _animations = [];
    private readonly AnimationPlayer _animationPlayer = new();
    private int _selectedAnimation;

    private SsaoPostEffect? _ssaoPostEffect;

    // Environment map (skybox) cubemap, owned by the resource manager's texture repository.
    private TextureRef _environmentMap = TextureRef.Null;

    /// <summary>
    /// Gets whether the current model has a skinned mesh whose skeleton can be displayed.
    /// </summary>
    public bool HasSkeleton { get; private set; }

    /// <summary>
    /// Gets the post effect drawing the bones of skinned meshes.
    /// </summary>
    public SkeletonPostEffect SkeletonEffect => _skeletonEffect;

    /// <summary>
    /// Gets or sets whether the bones of skinned meshes are drawn.
    /// </summary>
    public bool ShowSkeleton
    {
        set => _skeletonEffect.Enabled = value;
        get => _skeletonEffect.Enabled;
    }

    /// <summary>
    /// Gets whether the current model has a mesh with morph targets.
    /// </summary>
    public bool HasMorphTargets { get; private set; }

    /// <summary>
    /// Gets the post effect drawing the morph target displacements.
    /// </summary>
    public MorphPostEffect MorphEffect => _morphEffect;

    /// <summary>
    /// Gets or sets whether the morph target displacements are drawn.
    /// </summary>
    public bool ShowMorphDisplacement
    {
        set => _morphEffect.Enabled = value;
        get => _morphEffect.Enabled;
    }

    public bool EnableSSAO
    {
        set => _ssaoPostEffect!.Enabled = value;
        get => _ssaoPostEffect!.Enabled;
    }

    // Background import state. The off-thread preparation (parse/convert/record) runs on a
    // thread-pool task; the materializing flush is completed on the owning thread in OnTick.
    private Task<PreparedImport>? _pendingImport;
    private string? _pendingImportPath;

    // Path chosen in the async SDL file dialog, consumed at the start of the next tick so the
    // load runs on the render thread rather than inside the dialog callback.
    private string? _pendingOpenPath;
    private Node? _mainRoot;
    private DirectionalLightNode? _dirLight;
    private Size _viewportSize = new(1, 1);

    // Shadow-catching ground plane and the bounds of the current model it is fitted to.
    private MeshNode? _groundNode;
    private bool _showGround = true;
    private bool _hasModelBounds;
    private Vector3 _modelCenter;
    private float _modelRadius = 1f;

    // Import diagnostics state (consumed by error/warning windows in task 9.1)
    private IReadOnlyList<ImportDiagnostic> _importDiagnostics = [];
    private bool _showErrorWindow;
    private bool _showWarningWindow;

    // ImGui swapchain rendering state
    private readonly Framebuffer _imGuiFramebuffer = new();
    private readonly RenderPass _imGuiPass = new();
    private readonly Dependencies _imGuiDeps = new();

    // Post effects
    private readonly BorderHighlightPostEffect _borderHighlight = new();
    private readonly SkeletonPostEffect _skeletonEffect = new();

    // One line per vertex can be dense, so the morph displacement view starts hidden.
    private readonly MorphPostEffect _morphEffect = new() { Enabled = false };

    // Layout constants
    private const float ScenePanelWidth = 250f;
    private const float PropertiesPanelWidth = 300f;

    // Viewport-relative mouse tracking for camera input (used as fallback pointer location)
    private Vector2 _pointerLocation;

    // Timing
    private long _lastTimestamp = 0;

    // Importer config
    public readonly ImporterConfig ImportConfig = new()
    {
        DefaultShadingMode = Shaders.Frag.PBRShadingMode.PBR,
    };

    public override string Name => "glTF Importer";

    public DirectionalLightNode DirectionalLight =>
        _dirLight ?? throw new InvalidOperationException("Light node is not initialized.");

    /// <summary>
    /// Gets or sets whether the ground plane under the model is shown. It catches the model's
    /// shadows and is hidden while no model is loaded.
    /// </summary>
    public bool ShowGround
    {
        get => _showGround;
        set
        {
            _showGround = value;
            UpdateGroundVisibility();
        }
    }

    /// <summary>
    /// Gets or sets whether the shadow distance follows the model size and camera distance.
    /// When off, <see cref="ShadowMapConfig.MaxDistance"/> is set manually.
    /// </summary>
    public bool AutoShadowDistance { get; set; } = true;

    /// <summary>
    /// Gets the bounding radius of the current model (1 while no model is loaded).
    /// </summary>
    public float ModelRadius => _modelRadius;

    /// <summary>
    /// Sun elevation above the horizon in degrees. Drives the directional light while the sky
    /// atmosphere is enabled (otherwise the light follows the camera).
    /// </summary>
    public float SunElevationDeg { get; set; } = 20f;

    /// <summary>Sun azimuth around the world Y axis in degrees.</summary>
    public float SunAzimuthDeg { get; set; } = 135f;

    /// <summary>
    /// Gets or sets whether the viewport uses an orthographic camera instead of the perspective
    /// one. Switching keeps the camera position, target and framing. Enabling it returns to
    /// <see cref="CameraControllerMode.Orbit"/>, because an orthographic view does not change when
    /// the camera walks forward.
    /// </summary>
    public bool UseOrthographicCamera
    {
        get => _camera is OrthographicCamera;
        set
        {
            if (value != UseOrthographicCamera)
            {
                CameraMode = CameraControllerMode.Orbit;
                SwitchCamera(value);
            }
        }
    }

    /// <summary>
    /// Gets or sets how input moves the camera. Switching keeps the current view.
    /// <see cref="CameraControllerMode.Walkaround"/> switches to the perspective camera.
    /// </summary>
    public CameraControllerMode CameraMode
    {
        get => _cameraMode;
        set
        {
            if (value == _cameraMode)
            {
                return;
            }
            if (value == CameraControllerMode.Walkaround)
            {
                UseOrthographicCamera = false;
                SetCameraController(new WalkaroundCameraController(_camera));
            }
            else
            {
                SetOrbitTarget();
                SetCameraController(new OrbitCameraController(_camera));
            }
            _cameraMode = value;
        }
    }

    /// <summary>
    /// Gets or sets the walkaround speed in model radii per second, so it suits models of any size.
    /// </summary>
    public float MoveSpeed { get; set; } = 0.5f;

    /// <summary>
    /// Gets or sets the walkaround look sensitivity in radians per pixel of mouse movement.
    /// </summary>
    public float LookSensitivity { get; set; } = 0.003f;

    /// <param name="initialFile">Optional glTF/GLB file to load on startup.</param>
    public GltfImporterApp(string? initialFile = null)
        : base(
            new ApplicationConfig()
            {
                WindowResizable = true,
                WindowWidth = 1280,
                WindowHeight = 1080,
            }
        )
    {
        _pendingOpenPath = initialFile;
    }

    protected override void Initialize()
    {
        base.Initialize();

        // Create Vulkan graphics context
        _context = VulkanBuilder.Create(
            new VulkanContextConfig
            {
                TerminateOnValidationError = true,
                ForceIntegratedGPU = false,
                OnCreateSurface = CreateSurface,
                ShaderCacheDirectory = HelixToolkit.Nex.Sample.Application.Paths.ShaderCacheDir,
            },
            MainWindow.Instance,
            0
        );

        var windowSize = MainWindow.Size;
        _context.RecreateSwapchain(windowSize.Width, windowSize.Height);

        // Initialize camera
        _camera = new PerspectiveCamera()
        {
            // Initialize camera on the +Z side so the orbit controller's sign
            // conventions produce same-direction orbit and the conventional
            // glTF front faces are visible (Requirements 3.1, 3.2, 4.1).
            Position = new Vector3(0, 2, 5),
            Target = new Vector3(0, 0, 0),
            FarPlane = 10000,
            NearPlane = 0.01f,
        };
        _cameraController = new OrbitCameraController(_camera);

        // Build engine (offscreen rendering with post-effects)
        _engine = EngineBuilder
            .Create(_context)
            .WithDefaultNodes(false)
            .WithFXAA()
            .WithEnvironment()
            .WithSkyAtmosphere()
            .WithToneMappingMode(Shaders.ToneMappingMode.Reinhard)
            .WithTransparent(Engine.TransparentMode.WBOIT)
            .WithFPS()
            .WithSSAO()
            .WithShadowMap()
            .RenderToCustomTarget(GraphicsSettings.IntermediateTargetFormat)
            .WithPostEffects(effects =>
            {
                effects.AddEffect(_borderHighlight);
                effects.AddEffect(_skeletonEffect);
                effects.AddEffect(_morphEffect);
            })
            .Build();

        _ssaoPostEffect = _engine.GetPostEffect<SsaoPostEffect>();

        // Create render context
        _renderContext = _engine.CreateRenderContext();
        _renderContext.Initialize();

        // Load the environment cubemap (disabled by default; it can be re-enabled from the
        // properties panel) and start with the dynamic sky atmosphere, which also drives the
        // image-based lighting.
        SetupEnvironmentMap();
        _renderContext.SkyAtmosphere.Enabled = true;

        // Create the offscreen render target texture for the 3D viewport
        _renderContext.ResourceSet.AddTexture(
            ViewportTextureName,
            res =>
            {
                return res.Context.Context.CreateRenderTarget2D(
                    GraphicsSettings.IntermediateTargetFormat,
                    (uint)res.Context.WindowSize.Width,
                    (uint)res.Context.WindowSize.Height,
                    debugName: ViewportTextureName
                );
            }
        );

        // Create world data provider
        _worldDataProvider = _engine.CreateWorldDataProvider();
        _worldDataProvider.Initialize();

        _mainRoot = new Node(_worldDataProvider.World, "MainRoot");

        // Initialize ImGui renderer
        _imGuiRenderer = new ImGuiRenderer(_context, new ImGuiConfig());
        _imGuiRenderer.Initialize(_context.GetSwapchainFormat());

        // Configure the ImGui render pass for the swapchain
        _imGuiPass.Colors[0].ClearColor = new Color4(0.12f, 0.12f, 0.12f, 1.0f);
        _imGuiPass.Colors[0].LoadOp = LoadOp.Clear;
        _imGuiPass.Colors[0].StoreOp = StoreOp.Store;

        // Initialize UI panels
        _selectionManager = new SelectionManager();
        _sceneTreePanel = new SceneTreePanel(_selectionManager);
        _propertiesPanel = new PropertiesPanel(
            _selectionManager,
            _worldDataProvider,
            _renderContext,
            this
        );
        _viewportPanel = new ViewportPanel(_selectionManager, _cameraController);

        SetupLighting();
        SetupGround();
    }

    /// <summary>
    /// Builds an environment cubemap from six individual face images in
    /// <c>Assets/EnvironmentMaps/water</c> and assigns it to the render context's environment-map
    /// config, disabled by default because the sample starts with the sky atmosphere. When
    /// re-enabled, <c>EnvironmentMapNode</c> draws it as the scene background (once the sky
    /// atmosphere is turned off). The texture is owned by the resource manager's texture repository.
    /// <para>
    /// The faces are supplied in the standard cubemap order expected by
    /// <c>GetOrCreateCubeFromFiles</c>: +X, -X, +Y, -Y, +Z, -Z, which for a skybox-named face set
    /// maps to right, left, top, bottom, front, back.
    /// </para>
    /// </summary>
    private void SetupEnvironmentMap()
    {
        if (_engine is null || _renderContext is null)
        {
            return;
        }

        string dir = Path.Combine(
            HelixToolkit.Nex.Sample.Application.Paths.AssetsDir,
            "EnvironmentMaps",
            "water"
        );

        // Standard cubemap layer order: +X, -X, +Y, -Y, +Z, -Z.
        string[] facePaths =
        [
            Path.Combine(dir, "right.jpg"), // +X
            Path.Combine(dir, "left.jpg"), // -X
            Path.Combine(dir, "top.jpg"), // +Y
            Path.Combine(dir, "bottom.jpg"), // -Y
            Path.Combine(dir, "front.jpg"), // +Z
            Path.Combine(dir, "back.jpg"), // -Z
        ];

        try
        {
            _environmentMap = _engine.ResourceManager.TextureRepository.GetOrCreateCubeFromFiles(
                facePaths,
                generateMipmaps: true,
                "EnvironmentCubemap"
            );
            _renderContext.EnvironmentMap.Texture = _environmentMap;
            _renderContext.EnvironmentMap.Enabled = false;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to build environment cubemap from faces in: {Dir}", dir);
        }
    }

    private float ViewportAspect =>
        _viewportSize.Height > 0 ? (float)_viewportSize.Width / _viewportSize.Height : 1f;

    // Width of an orthographic view that shows what a perspective camera with the given vertical
    // field of view shows at the given distance, and the inverse.
    private static float OrthoWidthForDistance(float distance, float fov, float aspect) =>
        2f * distance * MathF.Tan(fov * 0.5f) * aspect;

    private static float DistanceForOrthoWidth(float width, float fov, float aspect) =>
        width / aspect / (2f * MathF.Tan(fov * 0.5f));

    /// <summary>
    /// Replaces the viewport camera with a perspective or orthographic one, copying the target, up
    /// vector and clip planes, and rebuilds the orbit controller from it so the orbit continues from
    /// the same view. The framing at the target is kept: switching to orthographic sets its width to
    /// what the perspective camera showed there, and switching back moves the perspective camera to
    /// the distance that shows the orthographic width (the orbit controller zooms orthographic
    /// cameras by width, so the two can differ).
    /// </summary>
    private void SwitchCamera(bool orthographic)
    {
        var offset = _camera.Position - _camera.Target;
        var distance = offset.Length();
        var direction = distance > 1e-6f ? offset / distance : Vector3.UnitZ;

        Camera next;
        if (orthographic)
        {
            if (_camera is PerspectiveCamera perspective)
            {
                _perspectiveFov = perspective.Fov;
            }
            next = new OrthographicCamera
            {
                Width = OrthoWidthForDistance(distance, _perspectiveFov, ViewportAspect),
                Position = _camera.Position,
            };
        }
        else
        {
            var width = (_camera as OrthographicCamera)?.Width ?? 10f;
            next = new PerspectiveCamera
            {
                Fov = _perspectiveFov,
                Position =
                    _camera.Target
                    + direction * DistanceForOrthoWidth(width, _perspectiveFov, ViewportAspect),
            };
        }
        next.Target = _camera.Target;
        next.Up = _camera.Up;
        next.NearPlane = _camera.NearPlane;
        next.FarPlane = _camera.FarPlane;
        _camera = next;

        SetCameraController(new OrbitCameraController(_camera));
    }

    private void SetCameraController(ICameraController controller)
    {
        _cameraController = controller;
        if (_viewportPanel is not null)
        {
            _viewportPanel.CameraController = controller;
        }
    }

    /// <summary>
    /// Moves the camera target along the view direction to the depth of the model center. The
    /// walkaround controller keeps the target one unit ahead of the camera, which is no useful
    /// orbit center.
    /// </summary>
    private void SetOrbitTarget()
    {
        var direction = Vector3.Normalize(_camera.Target - _camera.Position);
        var depth = Vector3.Dot(_modelCenter - _camera.Position, direction);
        // The model center may be beside or behind the camera.
        depth = MathF.Max(depth, _modelRadius * 0.1f);
        _camera.Target = _camera.Position + direction * depth;
    }

    /// <summary>
    /// Forwards the settings and the pressed movement keys to the walkaround controller, if active.
    /// </summary>
    private void UpdateWalkaroundInput()
    {
        if (_cameraController is not WalkaroundCameraController walkaround)
        {
            return;
        }
        walkaround.MoveSpeed = MoveSpeed * _modelRadius;
        walkaround.LookSensitivity = LookSensitivity;

        // Ignore the keys while typing into a widget and, like the mouse input, without a model.
        var active = _currentModelRoot is not null && !Gui.GetIO().WantTextInput;
        walkaround.SetMovementInput(
            forward: active && Gui.IsKeyDown(ImGuiKey.W),
            backward: active && Gui.IsKeyDown(ImGuiKey.S),
            left: active && Gui.IsKeyDown(ImGuiKey.A),
            right: active && Gui.IsKeyDown(ImGuiKey.D),
            up: active && Gui.IsKeyDown(ImGuiKey.Space),
            down: active
                && (Gui.IsKeyDown(ImGuiKey.LeftCtrl) || Gui.IsKeyDown(ImGuiKey.RightCtrl))
        );
        walkaround.IsSprinting =
            Gui.IsKeyDown(ImGuiKey.LeftShift) || Gui.IsKeyDown(ImGuiKey.RightShift);
    }

    private void SetupLighting()
    {
        if (_worldDataProvider is null)
            return;
        // Add a directional light to the scene
        _dirLight = new DirectionalLightNode(_worldDataProvider.World, "Directional Light")
        {
            Color = Color.WhiteSmoke,
            Intensity = 0.8f,
        };
        _mainRoot?.AddChild(_dirLight);
    }

    /// <summary>
    /// Creates a ground plane that catches the model's shadows. It is a unit plane (top face at
    /// y = 0) that <see cref="FitGroundToModel"/> scales and moves under each loaded model. It receives
    /// shadows but does not cast them, and is not pickable.
    /// </summary>
    private void SetupGround()
    {
        if (_engine is null || _worldDataProvider is null)
            return;
        var builder = new MeshBuilder(true, true, true);
        builder.AddBox(new Vector3(0, -0.005f, 0), 1f, 0.01f, 1f);
        var geometry = builder.ToGeometry();
        _engine.ResourceManager.Geometries.Add(geometry);

        var material = _engine.ResourceManager.PBRPropertyManager.Create(
            Shaders.Frag.PBRShadingMode.PBR
        );
        material.Properties.Albedo = new Vector3(0.6f);
        material.Properties.Roughness = 0.9f;
        material.Properties.Metallic = 0f;
        material.Properties.Ao = 1f;
        material.Properties.Opacity = 1f;
        material.NotifyUpdated();

        var info = new MeshDrawInfo(geometry, material, hitable: false) { CastShadow = false };
        // Hidden until a model is loaded and fitted.
        _groundNode = new MeshNode(_worldDataProvider.World, "Ground", info) { Enabled = false };
        _mainRoot?.AddChild(_groundNode);
    }

    /// <summary>
    /// Places the ground plane under the model bounds, three model radii wide.
    /// </summary>
    private void FitGroundToModel(BoundingBox bound)
    {
        if (_groundNode is null)
            return;
        _groundNode.Transform = new Transform
        {
            Translation = new Vector3(_modelCenter.X, bound.Minimum.Y, _modelCenter.Z),
            Scale = new Vector3(_modelRadius * 6f),
        };
        UpdateGroundVisibility();
    }

    private void UpdateGroundVisibility()
    {
        if (_groundNode is not null)
        {
            _groundNode.Enabled = _showGround && _hasModelBounds;
        }
    }

    /// <summary>
    /// Fits the shadow distance to the model: it covers the model and the ground around it from the
    /// current camera distance, so shadows stay sharp for small models and still reach large ones.
    /// </summary>
    private void UpdateShadowDistance()
    {
        if (!AutoShadowDistance || !_hasModelBounds || _renderContext is null)
            return;
        var shadows = _renderContext.ShadowMap;
        var cameraDistance = Vector3.Distance(_camera.Position, _modelCenter);
        // The ground extends three radii from the center.
        shadows.MaxDistance = MathF.Max(cameraDistance + _modelRadius * 3f, 0.1f);
        // Capture casters up to the model's far side, whatever the light angle.
        shadows.CasterExtrusion = MathF.Max(_modelRadius * 2f, 0.1f);
    }

    protected override void HandleResize(int width, int height)
    {
        // Skip swapchain recreation when minimized (either dimension is 0)
        if (width <= 0 || height <= 0)
            return;

        _context?.RecreateSwapchain(width, height);
        base.HandleResize(width, height);
    }

    protected override void OnTick()
    {
        if (
            _engine is null
            || _renderContext is null
            || _imGuiRenderer is null
            || _context is null
            || _worldDataProvider is null
            || _cameraController is null
            || _viewportPanel is null
            || _sceneTreePanel is null
            || _propertiesPanel is null
        )
            return;

        // --- Start a load requested from the async file dialog ---
        if (_pendingOpenPath is { } openPath)
        {
            _pendingOpenPath = null;
            LoadFile(openPath);
        }

        // --- Complete any background import on the owning thread ---
        // PrepareImportAsync did the heavy work (parse/convert/record) off-thread; the flush that
        // mutates the ECS world must run here, on the world's owning (render) thread.
        if (_pendingImport is { IsCompleted: true } importTask)
        {
            var path = _pendingImportPath ?? string.Empty;
            _pendingImport = null;
            _pendingImportPath = null;
            CompletePendingImport(importTask, path);
        }

        // Timing
        if (_lastTimestamp == 0)
            _lastTimestamp = Stopwatch.GetTimestamp();
        float delta = (float)(Stopwatch.GetTimestamp() - _lastTimestamp) / Stopwatch.Frequency;
        _lastTimestamp = Stopwatch.GetTimestamp();

        var windowSize = MainWindow.Size;
        float displayWidth = windowSize.Width / _imGuiRenderer.DisplayScale;
        float displayHeight = windowSize.Height / _imGuiRenderer.DisplayScale;

        // --- ImGui begin frame ---
        _imGuiRenderer.BeginFrame(new Vector2(windowSize.Width, windowSize.Height));

        // --- Draw menu bar ---
        if (Gui.BeginMainMenuBar())
        {
            if (Gui.BeginMenu("File"))
            {
                if (Gui.MenuItem("Open"))
                {
                    // Async dialog: the result arrives via callback and is picked up next tick.
                    SdlFileDialog.OpenFile(
                        MainWindow.Instance,
                        path =>
                        {
                            if (!string.IsNullOrEmpty(path))
                            {
                                _pendingOpenPath = path;
                            }
                        },
                        ("glTF models (*.gltf, *.glb)", "gltf;glb"));
                }
                Gui.EndMenu();
            }
            Gui.EndMainMenuBar();
        }

        // --- Layout calculation ---
        float menuBarHeight = Gui.GetFrameHeight();
        float panelY = menuBarHeight;
        float panelHeight = displayHeight - menuBarHeight;
        float viewportWidth = displayWidth - ScenePanelWidth - PropertiesPanelWidth;

        // --- Draw panels ---
        _sceneTreePanel.Draw(
            _currentModelRoot,
            new Vector2(0f, panelY),
            new Vector2(ScenePanelWidth, panelHeight)
        );

        _viewportPanel.Draw(
            _engine,
            _renderContext.FinalOutputTexture,
            new Vector2(ScenePanelWidth, panelY),
            new Vector2(viewportWidth, panelHeight),
            _renderContext,
            _worldDataProvider,
            _currentModelRoot
        );

        _propertiesPanel.Draw(
            new Vector2(ScenePanelWidth + viewportWidth, panelY),
            new Vector2(PropertiesPanelWidth, panelHeight)
        );

        // --- Update viewport size from panel content region ---
        var newViewportSize = _viewportPanel.ContentSize;
        if (
            newViewportSize.Width != _viewportSize.Width
            || newViewportSize.Height != _viewportSize.Height
        )
        {
            _viewportSize = newViewportSize;
        }

        // --- Import error modal window ---
        if (_showErrorWindow)
        {
            Gui.OpenPopup("Import Error");
        }

        if (Gui.BeginPopupModal("Import Error", ImGuiWindowFlags.AlwaysAutoResize))
        {
            Gui.TextUnformatted("The file could not be imported. The following issues were found:");
            Gui.Separator();

            foreach (var diagnostic in _importDiagnostics)
            {
                Gui.TextUnformatted($"[{diagnostic.Severity}] {diagnostic.Message}");
            }

            Gui.Separator();
            if (Gui.Button("Dismiss"))
            {
                _showErrorWindow = false;
                _importDiagnostics = [];
                Gui.CloseCurrentPopup();
            }

            Gui.EndPopup();
        }

        // --- Import warning window (non-modal) ---
        if (_showWarningWindow)
        {
            if (Gui.Begin("Import Warnings", ref _showWarningWindow))
            {
                Gui.TextUnformatted("The model was imported with the following warnings:");
                Gui.Separator();

                foreach (var diagnostic in _importDiagnostics)
                {
                    Gui.TextUnformatted($"[{diagnostic.Severity}] {diagnostic.Message}");
                }
            }
            Gui.End();
        }

        DrawAnimationWindow();

        // --- ImGui end frame ---
        _imGuiRenderer.EndFrame();

        // --- Advance the model animation before the scene is rendered ---
        _animationPlayer.Update(delta);

        // --- Update camera controller ---
        UpdateWalkaroundInput();
        _cameraController.Update(delta);

        // --- Update light direction: the sun while the sky atmosphere is on, otherwise match
        // the camera (optional, for better default lighting) ---
        if (_renderContext.SkyAtmosphere.Enabled)
        {
            float elevation = SunElevationDeg * (MathF.PI / 180f);
            float azimuth = SunAzimuthDeg * (MathF.PI / 180f);
            var towardSun = new Vector3(
                MathF.Cos(elevation) * MathF.Sin(azimuth),
                MathF.Sin(elevation),
                MathF.Cos(elevation) * MathF.Cos(azimuth)
            );
            // Directional lights store the direction the light travels.
            _dirLight!.Direction = -towardSun;
        }
        else
        {
            _dirLight!.Direction = Vector3.Normalize(_camera.LookDir);
        }

        UpdateShadowDistance();

        // --- Update render context for the 3D viewport ---
        _renderContext.RenderParams.BackgroundColor = _background;
        _renderContext.Update(_viewportSize, _camera);
        _renderContext.SetPointer(_pointerLocation);

        // --- Step 1: Execute 3D render graph (offscreen) ---
        _engine.BeginFrame();
        var cmdBuf = _engine.RenderOffscreen(
            _renderContext,
            _worldDataProvider,
            ViewportTextureName
        );

        // --- Step 2: ImGui composite pass — renders to swapchain ---
        var swapchainTex = _context.GetCurrentSwapchainTexture();
        if (swapchainTex.Empty)
        {
            // The window is minimized: finish the recorded work without presenting it
            _engine.Submit(cmdBuf, TextureHandle.Null);
            return;
        }
        _imGuiFramebuffer.Colors[0].Texture = swapchainTex;
        _imGuiDeps.PushTexture(_renderContext.FinalOutputTexture);
        _imGuiRenderer.Render(cmdBuf, _imGuiPass, _imGuiFramebuffer, _imGuiDeps);

        // --- Submit & present ---
        _engine.Submit(cmdBuf, swapchainTex);
        _imGuiDeps.PopTexture();
    }

    // -------------------------------------------------------------------
    // Input handling — forward SDL events to ImGui IO
    // -------------------------------------------------------------------

    protected override void OnMouseMove(int x, int y, int xrel, int yrel)
    {
        if (_imGuiRenderer is null)
            return;

        var io = Gui.GetIO();
        io.AddMousePosEvent(x / _imGuiRenderer.DisplayScale, y / _imGuiRenderer.DisplayScale);

        // Track pointer location for render context (used by pointer ring effect)
        _pointerLocation = new Vector2(x, y);
    }

    protected override void OnMouseButtonDown(SDL_Button button)
    {
        base.OnMouseButtonDown(button);
        var io = Gui.GetIO();

        // Forward to ImGui — ViewportPanel handles camera/picking via ImGui internally
        switch (button)
        {
            case SDL_Button.Left:
                io.AddMouseButtonEvent(0, true);
                break;
            case SDL_Button.Right:
                io.AddMouseButtonEvent(1, true);
                break;
            case SDL_Button.Middle:
                io.AddMouseButtonEvent(2, true);
                break;
        }
    }

    protected override void OnMouseButtonUp(SDL_Button button)
    {
        var io = Gui.GetIO();

        // Forward to ImGui — ViewportPanel handles release via ImGui internally
        switch (button)
        {
            case SDL_Button.Left:
                io.AddMouseButtonEvent(0, false);
                break;
            case SDL_Button.Right:
                io.AddMouseButtonEvent(1, false);
                break;
            case SDL_Button.Middle:
                io.AddMouseButtonEvent(2, false);
                break;
        }
    }

    protected override void OnMouseWheel(int deltaX, int deltaY)
    {
        var io = Gui.GetIO();
        io.AddMouseWheelEvent(deltaX, deltaY);
    }

    protected override void OnKeyDown(SDL_Scancode scancode, bool repeat)
    {
        var io = Gui.GetIO();
        io.AddKeyEvent(SdlScancodeToImGuiKey(scancode), true);

        // Don't forward to camera handlers if ImGui wants the keyboard
        if (io.WantCaptureKeyboard)
            return;
    }

    protected override void OnKeyUp(SDL_Scancode scancode)
    {
        var io = Gui.GetIO();
        io.AddKeyEvent(SdlScancodeToImGuiKey(scancode), false);

        // Always clear key state even when ImGui captures keyboard (prevent stuck keys)
        // Future tasks will add keyboard shortcut state clearing here
    }

    protected override void OnDisplayScaleChanged(float scale)
    {
        if (_imGuiRenderer != null && scale != 0)
        {
            _imGuiRenderer.DisplayScale = scale;
        }
        base.OnDisplayScaleChanged(scale);
    }

    // -------------------------------------------------------------------
    // File loading and scene management
    // -------------------------------------------------------------------

    /// <summary>
    /// Begins loading a glTF/GLB file. The heavy preparation phase (parse, buffer load, mesh/
    /// material/texture/light conversion, and recording the scene into a command buffer) runs on a
    /// background thread; the result is materialized on the owning thread in <see cref="OnTick"/>.
    /// </summary>
    private void LoadFile(string filePath)
    {
        if (_worldDataProvider is null || _cameraController is null)
            return;

        // Only one import at a time; ignore new requests while one is in flight.
        if (_pendingImport is not null)
        {
            _logger.LogInformation(
                "An import is already in progress; ignoring request to load {FilePath}.",
                filePath
            );
            return;
        }

        var importer = new Importer();
        var worldData = _worldDataProvider;
        var config = ImportConfig;

        // Clear the current model up front, before the background load registers the new model's
        // geometry. While new static geometry is uploaded, the shared static-index buffer is rebuilt
        // on the render thread; if the old model were still being drawn it would render against that
        // in-flux buffer and corrupt for a few frames. Removing it now means nothing references the
        // shared buffer while it changes. Trade-off: the viewport is empty while the next model loads.
        _selectionManager?.Deselect();
        DisposeCurrentModel();
        // The ground is static geometry too: hide it while the shared static-index buffer is rebuilt
        // for the new model (see above). It is fitted and shown again once the model is framed.
        _hasModelBounds = false;
        UpdateGroundVisibility();

        _pendingImportPath = filePath;
        // Off-thread phase: file read, glTF parse, buffer decode, geometry upload via the async
        // transfer-queue path, and recording the scene. Material/texture conversion and node
        // construction happen on the render thread in PreparedImport.Complete (invoked from OnTick).
        _pendingImport = Task.Run(() => importer.PrepareImportAsync(filePath, worldData, config));
    }

    /// <summary>
    /// Completes a background import on the owning thread: flushes the recorded scene, attaches the
    /// result, and frames the camera. On failure, stores diagnostics for display.
    /// </summary>
    private void CompletePendingImport(Task<PreparedImport> importTask, string filePath)
    {
        if (_worldDataProvider is null)
            return;

        // A faulted preparation (I/O or parsing exception) surfaces as an error.
        if (importTask.IsFaulted)
        {
            var ex = importTask.Exception?.GetBaseException();
            _importDiagnostics =
            [
                new ImportDiagnostic(
                    DiagnosticSeverity.Error,
                    $"Failed to import {filePath}: {ex?.Message}",
                    "File",
                    -1
                ),
            ];
            _showErrorWindow = true;
            _showWarningWindow = false;
            _logger.LogError(ex, "Failed to import {FilePath}", filePath);
            return;
        }

        // Dispose releases prepared resources only if Complete is never reached; once Complete
        // runs, ownership transfers to the returned ImportResult, so this becomes a no-op.
        using var prepared = importTask.Result;

        // Materialize on the owning (render) thread.
        var result = prepared.Complete(_worldDataProvider);

        if (!result.Success)
        {
            // Import failed — store diagnostics for error window display (task 9.1)
            _importDiagnostics = result.Diagnostics;
            _showErrorWindow = true;
            _showWarningWindow = false;
            _logger.LogError(
                "Failed to import {FilePath}: {Count} diagnostic(s)",
                filePath,
                result.Diagnostics.Count
            );
            return;
        }

        // Success — attach the new model. The previous model was already cleared in LoadFile.
        _currentModelRoot = result.RootNode;
        _currentResourceManifest = result.Resources;
        _mainRoot?.AddChild(_currentModelRoot!);
        _worldDataProvider.World.SortSceneNodes();
        _worldDataProvider.World.UpdateTransforms();
        // Compute bounding volume and frame the camera
        ComputeBoundsAndFrameCamera(_currentModelRoot!);

        MarkDeformedMeshes();

        // Play the first animation, if any.
        _animations = result.Animations;
        _selectedAnimation = 0;
        if (_animations.Count > 0)
        {
            _animationPlayer.Clip = _animations[0];
            _animationPlayer.Play();
        }

        // Texture pixel data is already uploaded, but mipmap generation is deferred to the render
        // thread and runs on the next Engine.BeginFrame. Observe full GPU readiness without blocking
        // the render loop: WhenTexturesReadyAsync completes once those queued mipmaps are generated.
        int textureCount = result.Resources.TextureCount;
        var readyTimer = System.Diagnostics.Stopwatch.StartNew();
        _ = result
            .WhenTexturesReadyAsync()
            .ContinueWith(
                _ =>
                {
                    readyTimer.Stop();
                    _logger.LogInformation(
                        "All {Count} imported texture(s) for {FilePath} are GPU-ready "
                            + "(mipmaps generated) after {Ms} ms.",
                        textureCount,
                        filePath,
                        readyTimer.ElapsedMilliseconds
                    );
                },
                TaskScheduler.Default
            );

        // Handle warnings
        if (result.HasWarnings)
        {
            _importDiagnostics = result.Diagnostics;
            _showWarningWindow = true;
            _showErrorWindow = false;
            _logger.LogWarning(
                "Imported {FilePath} with {Count} warning(s)",
                filePath,
                result.Diagnostics.Count
            );
        }
        else
        {
            _importDiagnostics = [];
            _showWarningWindow = false;
            _showErrorWindow = false;
        }
    }

    /// <summary>
    /// Draws the playback controls of the current model's animations.
    /// </summary>
    private void DrawAnimationWindow()
    {
        if (_animations.Count == 0)
            return;
        Gui.SetNextWindowSize(new Vector2(360, 0), ImGuiCond.FirstUseEver);
        if (Gui.Begin("Animation"))
        {
            var names = _animations.Select(a => a.Name).ToArray();
            if (Gui.Combo("Clip", ref _selectedAnimation, names, names.Length))
            {
                _animationPlayer.Clip = _animations[_selectedAnimation];
            }

            if (Gui.Button(_animationPlayer.IsPlaying ? "Pause" : "Play"))
            {
                if (_animationPlayer.IsPlaying)
                    _animationPlayer.Pause();
                else
                    _animationPlayer.Play();
            }
            Gui.SameLine();
            if (Gui.Button("Stop"))
            {
                _animationPlayer.Stop();
            }
            Gui.SameLine();
            var loop = _animationPlayer.Loop;
            if (Gui.Checkbox("Loop", ref loop))
            {
                _animationPlayer.Loop = loop;
            }

            var speed = _animationPlayer.Speed;
            if (Gui.SliderFloat("Speed", ref speed, -2f, 2f))
            {
                _animationPlayer.Speed = speed;
            }

            var clip = _animationPlayer.Clip!;
            var time = _animationPlayer.Time;
            if (Gui.SliderFloat("Time", ref time, clip.StartTime, clip.EndTime, "%.2f s"))
            {
                _animationPlayer.Time = time;
            }
            Gui.TextUnformatted($"{clip.Channels.Count} channels, {clip.Duration:0.00} s");
        }
        Gui.End();
    }

    /// <summary>
    /// Adds a skeleton overlay to every skinned mesh so <see cref="SkeletonPostEffect"/> draws its
    /// bones, and a morph overlay to every morphed mesh so <see cref="MorphPostEffect"/> draws its
    /// displacements.
    /// </summary>
    private void MarkDeformedMeshes()
    {
        var world = _worldDataProvider!.World;
        var skinned = new List<HelixToolkit.Nex.ECS.Entity>();
        var morphed = new List<HelixToolkit.Nex.ECS.Entity>();
        foreach (var entity in world.GetComponentEntities<MeshDrawInfo>())
        {
            ref var mesh = ref entity.Get<MeshDrawInfo>();
            if (mesh.Skinning is not null)
            {
                skinned.Add(entity);
            }
            if (mesh.Morphing is not null)
            {
                morphed.Add(entity);
            }
        }
        foreach (var entity in skinned)
        {
            entity.Set(SkeletonPostEffect.SkeletonOverlay.Default);
        }
        foreach (var entity in morphed)
        {
            entity.Set(MorphPostEffect.MorphOverlay.Default);
        }
        HasSkeleton = skinned.Count > 0;
        HasMorphTargets = morphed.Count > 0;
    }

    /// <summary>
    /// Disposes the currently loaded model's root node and all its children,
    /// releasing ECS entities and GPU resources tracked by the import manifest.
    /// </summary>
    private void DisposeCurrentModel()
    {
        HasSkeleton = false;
        HasMorphTargets = false;
        if (_currentModelRoot is null)
            return;
        _animationPlayer.Stop();
        _animationPlayer.Clip = null;
        _animations = [];
        _mainRoot?.RemoveChild(_currentModelRoot);
        _currentModelRoot.Dispose();
        _currentModelRoot = null;

        _currentResourceManifest?.DisposeAll();
        _currentResourceManifest = null;
    }

    /// <summary>
    /// Traverses the scene graph to compute an axis-aligned bounding box,
    /// then focuses the camera on the bounding center at an appropriate distance.
    /// </summary>
    private void ComputeBoundsAndFrameCamera(Node rootNode)
    {
        var bound = rootNode.GetMeshBound();
        if (bound.IsEmpty)
        {
            // Nothing to frame, e.g. a file with only lights or cameras.
            return;
        }

        var center = (bound.Minimum + bound.Maximum) * 0.5f;
        //rootNode.Transform.Translation = -center;
        var extents = bound.Maximum - bound.Minimum;
        float radius = extents.Length() * 0.5f;

        // Set orbit distance to frame the model (use 2x radius for comfortable framing)
        float distance = Math.Max(radius * 2f, 0.05f);
        _cameraController!.FocusOn(center, distance);

        if (float.IsFinite(radius) && radius > 0f)
        {
            _modelCenter = center;
            _modelRadius = radius;
            _hasModelBounds = true;
            FitGroundToModel(bound);
            // Soft-shadow radius is in world units: start with a penumbra proportional to the model.
            if (_renderContext is not null)
            {
                _renderContext.ShadowMap.Softness = radius * 0.02f;
            }
        }
        if (_camera is OrthographicCamera ortho)
        {
            // The orthographic view size does not depend on distance; match the perspective framing.
            ortho.Width = OrthoWidthForDistance(distance, _perspectiveFov, ViewportAspect);
        }
    }

    public void UpdateShadingMode()
    {
        if (_currentResourceManifest is null || _worldDataProvider is null)
        {
            return;
        }
        foreach (var materialProp in _currentResourceManifest.Materials)
        {
            materialProp.MaterialTypeName = ImportConfig.DefaultShadingMode.ToString();
        }

        // Changing MaterialTypeName updates each material's MaterialTypeId, but the draw streams
        // group draws by material type and only re-evaluate on an EntityChanged notification.
        // Re-set every MeshDrawInfo component so the streams observe the new material type id and
        // rebuild their GPU draw commands for the already-rendered meshes.
        var world = _worldDataProvider.World;
        var comps = world.GetComponents<MeshDrawInfo>();
        foreach (var entity in comps.GetEntities())
        {
            entity.NotifyComponentChanged<MeshDrawInfo>();
        }
    }

    // -------------------------------------------------------------------
    // Cleanup
    // -------------------------------------------------------------------

    protected override void OnDisposing()
    {
        _pendingImport?.Wait();
        _pendingImport?.Result?.Dispose();
        _pendingImport = null;

        _selectionManager?.Deselect();
        _currentResourceManifest?.DisposeAll();
        _currentResourceManifest = null;
        _mainRoot?.Dispose();
        _imGuiRenderer?.Dispose();
        _worldDataProvider?.Dispose();
        _renderContext?.Teardown();
        _engine?.Dispose();
        _context?.Dispose();
        base.OnDisposing();
    }

    // -------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------

    private static ImGuiKey SdlScancodeToImGuiKey(SDL_Scancode scancode)
    {
        return scancode switch
        {
            SDL_Scancode.W => ImGuiKey.W,
            SDL_Scancode.A => ImGuiKey.A,
            SDL_Scancode.S => ImGuiKey.S,
            SDL_Scancode.D => ImGuiKey.D,
            SDL_Scancode.Space => ImGuiKey.Space,
            SDL_Scancode.LeftControl => ImGuiKey.LeftCtrl,
            SDL_Scancode.RightControl => ImGuiKey.RightCtrl,
            SDL_Scancode.LeftShift => ImGuiKey.LeftShift,
            SDL_Scancode.RightShift => ImGuiKey.RightShift,
            SDL_Scancode.Escape => ImGuiKey.Escape,
            SDL_Scancode.Tab => ImGuiKey.Tab,
            SDL_Scancode.Return => ImGuiKey.Enter,
            SDL_Scancode.Backspace => ImGuiKey.Backspace,
            SDL_Scancode.Delete => ImGuiKey.Delete,
            SDL_Scancode.Left => ImGuiKey.LeftArrow,
            SDL_Scancode.Right => ImGuiKey.RightArrow,
            SDL_Scancode.Up => ImGuiKey.UpArrow,
            SDL_Scancode.Down => ImGuiKey.DownArrow,
            _ => ImGuiKey.None,
        };
    }
}
