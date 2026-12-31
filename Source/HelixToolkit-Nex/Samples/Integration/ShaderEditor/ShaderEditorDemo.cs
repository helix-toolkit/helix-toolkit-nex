using System.Diagnostics;
using System.Numerics;
using HelixToolkit.Nex;
using HelixToolkit.Nex.Engine;
using HelixToolkit.Nex.Engine.CameraControllers;
using HelixToolkit.Nex.Engine.Cameras;
using HelixToolkit.Nex.Engine.Components;
using HelixToolkit.Nex.Geometries;
using HelixToolkit.Nex.Graphics;
using HelixToolkit.Nex.ImGui;
using HelixToolkit.Nex.Material;
using HelixToolkit.Nex.Maths;
using HelixToolkit.Nex.Rendering;
using HelixToolkit.Nex.Scene;
using HelixToolkit.Nex.Shaders;
using HelixToolkit.Nex.Shaders.Frag;
using TextureHandle = HelixToolkit.Nex.Handle<HelixToolkit.Nex.Graphics.Texture>;
using Viewport = HelixToolkit.Nex.ImGui.Viewport;

namespace ShaderEditor;

/// <summary>
/// Shows a scene next to a text editor for the GLSL files it is rendered with. The editor only saves the
/// files. <see cref="ShaderHotReload"/> notices the change and rebuilds the pipelines.
/// </summary>
internal sealed partial class ShaderEditorDemo(IContext context, ErrorLog log, string? shaderDirectory)
    : IDisposable
{
    private const string ViewportTextureName = "ViewportTexture";

    private readonly IContext _context = context;
    private readonly ErrorLog _log = log;
    private readonly string? _shaderDirectory = shaderDirectory;
    private readonly List<PBRMaterialProperties> _materials = [];
    private readonly Camera _camera = new PerspectiveCamera
    {
        Position = new Vector3(0f, 5.5f, -15f),
        Target = new Vector3(0f, 0.8f, 0f),
        FarPlane = 200,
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
    private Size _viewportSize = new(1, 1);
    private long _lastTimestamp = Stopwatch.GetTimestamp();

    public ImGuiRenderer? ImGui => _imGuiRenderer;

    /// <summary>Raised when the application can close, see <see cref="RequestClose"/>.</summary>
    public event Action? CloseConfirmed;

    public void Initialize()
    {
        _engine = EngineBuilder
            .Create(_context)
            .WithShaderHotReload(_shaderDirectory)
            .WithDefaultNodes(false)
            .WithSSAO()
            .WithBloom()
            .WithSMAA()
            .RenderToCustomTarget(GraphicsSettings.IntermediateTargetFormat)
            .Build();

        _renderContext = _engine.CreateRenderContext();
        _renderContext.Initialize();
        _renderContext.ResourceSet.AddTexture(
            ViewportTextureName,
            _ =>
                _context.CreateRenderTarget2D(
                    GraphicsSettings.IntermediateTargetFormat,
                    (uint)_renderContext.WindowSize.Width,
                    (uint)_renderContext.WindowSize.Height,
                    debugName: ViewportTextureName
                )
        );

        _worldDataProvider = _engine.CreateWorldDataProvider();
        _worldDataProvider.Initialize();
        BuildScene(_engine, _worldDataProvider);

        _orbitController = new OrbitCameraController(_camera);
        _viewport = new Viewport(_renderContext, _orbitController);

        _imGuiRenderer = new ImGuiRenderer(_context, new ImGuiConfig());
        _imGuiRenderer.Initialize(_context.GetSwapchainFormat());
        _imGuiPass.Colors[0].ClearColor = new Color4(0.1f, 0.1f, 0.1f, 1f);
        _imGuiPass.Colors[0].LoadOp = LoadOp.Clear;
        _imGuiPass.Colors[0].StoreOp = StoreOp.Store;

        InitializeEditor(_engine.ShaderHotReload);
    }

    private void BuildScene(Engine engine, WorldDataProvider worldDataProvider)
    {
        var world = worldDataProvider.World;
        var root = new Node(world, "Root");

        AddMesh("Ground", b => b.AddBox(new Vector3(0f, -0.1f, 0f), 16f, 0.2f, 12f), Vector3.Zero, (ref PBRProperties m) =>
        {
            m.Albedo = new Vector3(0.2f, 0.21f, 0.23f);
            m.Roughness = 0.8f;
        });
        AddMesh("Gold", AddSphere, new Vector3(-3.2f, 1.2f, 0f), (ref PBRProperties m) =>
        {
            m.Albedo = new Vector3(1f, 0.72f, 0.3f);
            m.Metallic = 1f;
            m.Roughness = 0.3f;
        });
        AddMesh("Plastic", AddSphere, new Vector3(0f, 1.2f, 0f), (ref PBRProperties m) =>
        {
            m.Albedo = new Vector3(0.75f, 0.08f, 0.08f);
            m.Roughness = 0.35f;
        });
        AddMesh("Glow", AddSphere, new Vector3(3.2f, 1.2f, 0f), (ref PBRProperties m) =>
        {
            m.Albedo = new Vector3(0.1f, 0.3f, 0.8f);
            m.Emissive = new Vector3(0.2f, 0.9f, 2.5f);
            m.Roughness = 0.5f;
        });
        AddMesh("Box", b => b.AddBox(Vector3.Zero, 2f, 2f, 2f), new Vector3(-1.5f, 1f, 3.5f), (ref PBRProperties m) =>
        {
            m.Albedo = new Vector3(0.2f, 0.6f, 0.25f);
            m.Roughness = 0.6f;
        });

        var sun = new Node(world, "Sun");
        sun.Entity.Set(
            new DirectionalLightInfo
            {
                Direction = Vector3.Normalize(new Vector3(0.6f, -1.2f, 1f)),
                Color = new Color4(1f, 0.97f, 0.9f, 1f),
                Intensity = 1.2f,
            }
        );
        sun.Transform = new Transform();
        root.AddChild(sun);

        var lightPosition = new Vector3(5f, 5f, -4f);
        var fill = new Node(world, "FillLight");
        fill.Entity.Set(
            new RangeLightInfo(RangeLightType.Point)
            {
                Position = lightPosition,
                Color = new Color4(0.5f, 0.65f, 1f, 1f),
                Intensity = 3f,
                Range = 40f,
            }
        );
        fill.Transform = new Transform { Translation = lightPosition };
        root.AddChild(fill);

        static void AddSphere(MeshBuilder builder) => builder.AddSphere(Vector3.Zero, 1.2f, 48, 48);

        void AddMesh(
            string name,
            Action<MeshBuilder> build,
            Vector3 position,
            MaterialSetup setup
        )
        {
            var builder = new MeshBuilder(true, true, true);
            build(builder);
            var geometry = builder.ToGeometry();
            engine.ResourceManager.Geometries.Add(geometry);

            var material = engine.ResourceManager.PBRPropertyManager.Create(PBRShadingMode.PBR);
            setup(ref material.Properties);
            material.NotifyUpdated();
            _materials.Add(material);

            root.AddChild(
                new MeshNode(world, name)
                {
                    Transform = new Transform { Translation = position },
                    Geometry = geometry,
                    MaterialProperties = material,
                }
            );
        }
    }

    private delegate void MaterialSetup(ref PBRProperties properties);

    public void Render(int width, int height)
    {
        if (_engine is null || _renderContext is null || _imGuiRenderer is null)
        {
            return;
        }
        var delta = (float)Stopwatch.GetElapsedTime(_lastTimestamp).TotalSeconds;
        _lastTimestamp = Stopwatch.GetTimestamp();

        _imGuiRenderer.BeginFrame(new Vector2(width, height));
        DrawGui(
            _renderContext.FinalOutputTexture,
            new Vector2(width, height) / _imGuiRenderer.DisplayScale
        );
        _imGuiRenderer.EndFrame();

        _orbitController?.Update(delta);
        _renderContext.Update(_viewportSize, _camera);

        // Changed shaders are reloaded here. Only the errors of the reload are of interest.
        _log.Clear();
        _engine.BeginFrame();

        var cmdBuf = _engine.RenderOffscreen(
            _renderContext,
            _worldDataProvider!,
            ViewportTextureName
        );

        var swapchainTexture = _context.GetCurrentSwapchainTexture();
        if (swapchainTexture.Empty)
        {
            // The window is minimized: finish the recorded work without presenting it
            _engine.Submit(cmdBuf, TextureHandle.Null);
            return;
        }
        _imGuiFramebuffer.Colors[0].Texture = swapchainTexture;
        using var scope = _imGuiDeps.PushTextureScoped(_renderContext.FinalOutputTexture);
        _imGuiRenderer.Render(cmdBuf, _imGuiPass, _imGuiFramebuffer, _imGuiDeps);
        _engine.Submit(cmdBuf, swapchainTexture);
    }

    public void Dispose()
    {
        foreach (var material in _materials)
        {
            material.Dispose();
        }
        _materials.Clear();
        _imGuiRenderer?.Dispose();
        _renderContext?.Dispose();
        _worldDataProvider?.Dispose();
        _engine?.Dispose();
    }
}
