using System.Diagnostics;
using System.Numerics;
using HelixToolkit.Nex;
using HelixToolkit.Nex.ECS;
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
using HelixToolkit.Nex.Rendering.Components;
using HelixToolkit.Nex.Scene;
using HelixToolkit.Nex.Shaders;
using Microsoft.Extensions.Logging;
using static HelixToolkit.Nex.Rendering.PostEffects.BorderHighlightPostEffect;
using Gui = ImGuiNET.ImGui;
using TextureHandle = HelixToolkit.Nex.Handle<HelixToolkit.Nex.Graphics.Texture>;
using Viewport = HelixToolkit.Nex.ImGui.Viewport;

/// <summary>
/// Comprehensive point cloud rendering demo with:
/// - Multiple point cloud entities
/// - Compute shaders that animate the points on the GPU (see <see cref="PointEffects"/>)
/// - GPU picking (click a point to select its entity)
/// - ImGui controls for point size, colour, min screen size, add/remove clouds
/// - Orbit camera with keyboard (WASD) fallback
/// </summary>
internal sealed class PointsDemo : IDisposable
{
    private static readonly ILogger _logger = LogManager.Create<PointsDemo>();
    private const string ViewportTextureName = "ViewportTexture";

    private readonly IContext _context;
    private Engine? _engine;
    private RenderContext? _renderContext;
    private WorldDataProvider? _worldDataProvider;
    private ImGuiRenderer? _imGuiRenderer;
    private Node? _root;

    // Camera
    private Camera _camera = new PerspectiveCamera();
    private OrbitCameraController? _orbitController;
    private Viewport? _viewport;
    private long _lastTimestamp;

    // ImGui composite state
    private readonly Framebuffer _imGuiFramebuffer = new();
    private readonly RenderPass _imGuiPass = new();
    private readonly Dependencies _imGuiDeps = new();
    private Size _viewportSize = new(1, 1);

    // Scene entities
    private readonly List<PointCloudEntry> _pointClouds = [];
    private Entity _selectedEntity = Entity.Null;
    private int _pickedEntityId;
    private uint _pickedInstanceIdx;

    // Global tunables
    private float _globalPointSize = 0.1f;
    private bool _fixedSize = false;

    // Custom point material types registered by this demo
    private string[] _materialTypes = [];

    public ImGuiRenderer? ImGui => _imGuiRenderer;

    public PointsDemo(IContext context)
    {
        _context = context;
    }

    // ------------------------------------------------------------------
    // Initialization
    // ------------------------------------------------------------------

    public void Initialize(int width, int height)
    {
        _camera = new PerspectiveCamera
        {
            Position = new Vector3(0, 10, -52),
            Target = new Vector3(0, 1, 0),
            FarPlane = 500,
        };
        _orbitController = new OrbitCameraController(_camera);

        // Register custom point material shaders before building the engine
        RegisterCustomPointMaterials();

        // Build the engine with the point rendering node
        _engine = EngineBuilder
            .Create(_context)
            .WithDefaultNodes()
            .WithFPS()
            .RenderToCustomTarget(GraphicsSettings.IntermediateTargetFormat)
            .Build();
        _renderContext = _engine.CreateRenderContext();
        _renderContext.Initialize();
        _renderContext.ResourceSet.AddTexture(
            ViewportTextureName,
            res =>
            {
                return _context.CreateRenderTarget2D(
                    GraphicsSettings.IntermediateTargetFormat,
                    (uint)_renderContext.WindowSize.Width,
                    (uint)_renderContext.WindowSize.Height,
                    debugName: ViewportTextureName
                );
            }
        );

        // Reusable 3D viewport: wires the render context and orbit controller, and
        // forwards pick clicks to the existing Pick handler. DpiScale is left at the
        // default of 1 because the demo already converts display size to logical units.
        _viewport = new Viewport(_renderContext, _orbitController) { PickCallback = Pick };

        _worldDataProvider = _engine.CreateWorldDataProvider();
        _worldDataProvider.Initialize();

        // Build the scene
        BuildScene();

        // ImGui setup
        _imGuiRenderer = new ImGuiRenderer(_context, new ImGuiConfig());
        _imGuiRenderer.Initialize(_context.GetSwapchainFormat());

        _imGuiPass.Colors[0].ClearColor = new Color4(0.08f, 0.08f, 0.10f, 1.0f);
        _imGuiPass.Colors[0].LoadOp = LoadOp.Clear;
        _imGuiPass.Colors[0].StoreOp = StoreOp.Store;
    }

    // ------------------------------------------------------------------
    // Custom point material registration
    // ------------------------------------------------------------------

    /// <summary>
    /// Registers several custom point material shaders to demonstrate the
    /// <see cref="PointMaterialRegistry"/> extensibility.
    /// </summary>
    private void RegisterCustomPointMaterials()
    {
        var materials = new List<string>();
        // Collect the built-in default first
        materials.Add("Default");

        // 1. Square — no SDF, simple axis-aligned square
        PointMaterialRegistry.Register(
            name: "Square",
            getPointColorImpl: """
                // Flat square – no distance discard, just vertex color
                vec4 color = getColor();
                if (v_textureIndex > 0u) {
                    vec2 texUv = getUV() * 0.5 + 0.5;
                    color *= textureBindless2D(getTextureId(), getSamplerId(), texUv);
                }
                return color;
            """
        );
        materials.Add("Square");

        // 2. Diamond — rotated square clipped to a diamond shape, hue shifts over time
        var diamondId = PointMaterialRegistry.Register(
            name: "Diamond",
            getPointColorImpl: """
                vec2 uv = abs(getUV());
                float d = uv.x + uv.y;
                if (d > 1.0) discard;

                float timeMs = float(getTimeMs() % 10000) / 1000;
                float edgeWidth = 2.0 / max(getPointSize(), 1.0);
                float alpha = 1.0 - smoothstep(1.0 - edgeWidth, 1.0, d);
                vec4 color = getColor();
                // Cycle hue over time: rotate RGB channels
                float shift = fract(timeMs * 0.15);
                color.rgb = mix(color.rgb, color.gbr, shift);
                color.a *= alpha;
                return color;
            """
        );
        materials.Add("Diamond");

        // 3. Ring — hollow circle with time-animated thickness
        var ringId = PointMaterialRegistry.Register(
            name: "Ring",
            getPointColorImpl: """
                float dist = length(getUV());
                if (dist > 1.0) discard;

                float timeMs = float(getTimeMs() % 100000) / 1000;
                // Animate thickness between 0.15 and 0.35
                float thickness = 0.25 + 0.10 * sin(timeMs * 2.0);
                float inner = 1.0 - thickness;
                if (dist < inner) discard;

                float edgeWidth = 2.0 / max(getPointSize(), 1.0);
                float alpha = smoothstep(inner - edgeWidth, inner, dist)
                            * (1.0 - smoothstep(1.0 - edgeWidth, 1.0, dist));
                vec4 color = getColor();
                // Tint toward bright cyan at peak thickness
                float blend = 0.5 + 0.5 * sin(timeMs * 2.0);
                color.rgb = mix(color.rgb, vec3(0.2, 0.9, 1.0), blend * 0.4);
                color.a *= alpha;
                return color;
            """
        );
        materials.Add("Ring");

        // 4. Pulsing — animated pulse using getTimeMs()
        var pulsingId = PointMaterialRegistry.Register(
            name: "Pulsing",
            getPointColorImpl: """
                float dist = dot(getUV(), getUV());
                if (dist > 1.0) discard;

                float timeMs = float(getTimeMs() % 100000) / 1000;
                float pulse = 0.5 + 0.5 * sin(timeMs * 4.0 + dist * 6.0);
                float edgeWidth = 2.0 / max(getPointSize(), 1.0);
                float alpha = 1.0 - smoothstep(1.0 - edgeWidth, 1.0, dist);

                vec4 color = getColor();
                color.rgb *= (0.5 + 0.5 * pulse);
                color.a *= alpha;
                return color;
            """
        );
        materials.Add("Pulsing");

        // 5. Gradient Disc — radial gradient with time-animated center color
        var gradientDiscId = PointMaterialRegistry.Register(
            name: "GradientDisc",
            getPointColorImpl: """
                float dist = length(getUV());
                if (dist > 1.0) discard;

                float timeMs = float(getTimeMs() % 10000) / 1000;
                // Cycle center color through warm tones over time
                vec4 centerColor = vec4(
                    0.8 + 0.2 * sin(timeMs * 1.5),
                    0.6 + 0.4 * sin(timeMs * 1.0 + 1.0),
                    0.3 + 0.3 * sin(timeMs * 0.7 + 2.0),
                    1.0
                );
                vec4 edgeColor = getColor();
                vec4 color = mix(centerColor, edgeColor, dist);

                float edgeWidth = 2.0 / max(getPointSize(), 1.0);
                color.a *= 1.0 - smoothstep(1.0 - edgeWidth, 1.0, dist);
                return color;
            """
        );
        materials.Add("GradientDisc");

        _materialTypes = materials.ToArray();

        _logger.LogInformation(
            "Registered {Count} custom point material types.",
            _materialTypes.Length - 1
        );
    }

    // ------------------------------------------------------------------
    // Scene building helpers
    // ------------------------------------------------------------------

    private void BuildScene()
    {
        var world = _worldDataProvider!.World;
        _root = new Node(world) { Name = "Root" };

        // Add a directional light so the viewport isn't pure black if someone
        // toggles on a mesh later.
        var lightNode = new Node(world) { Name = "DirectionalLight" };
        lightNode.Entity.Set(
            new DirectionalLightInfo
            {
                Light = new DirectionalLight
                {
                    Direction = Vector3.Normalize(new Vector3(0.5f, -1f, 0.5f)),
                    Color = new Vector3(1f, 0.98f, 0.95f),
                    Intensity = 0.8f,
                },
            }
        );
        _root.AddChild(lightNode);

        // The points of the first clouds keep their shape and color. The other effects compute both, so they
        // only need the number, center and radius of the points.
        AddPointCloud("Sphere", GenerateSphere(10_000, 4f, Vector3.Zero), new Color4(0.2f, 0.7f, 1.0f, 1.0f), "Dissolve");
        AddPointCloud(
            "Helix",
            GenerateHelix(6_000, 4f, 9f, 3, new Vector3(12, -9, 0)),
            Color4.White,
            "Light Stream"
        );
        AddPointCloud(
            "Random Cluster",
            GenerateRandomCluster(8_000, 5f, new Vector3(-12, -9, 0)),
            new Color4(0.3f, 1.0f, 0.3f, 1.0f),
            "Swarm"
        );
        AddPointCloud("Ocean", GenerateGrid(22_500, 13f, 13f, new Vector3(0, -10, 0)), Color4.White, "Ocean");
        AddPointCloud("Fireworks", GenerateSphere(18_000, 9f, new Vector3(0, 13, 0)), Color4.White, "Fireworks");
        AddPointCloud("Galaxy", GenerateSphere(20_000, 7f, new Vector3(-11.5f, 4, 0)), Color4.White, "Galaxy");
        AddPointCloud("Shapes", GenerateSphere(16_000, 6f, new Vector3(12, 4, 0)), Color4.White, "Shape Morph");
    }

    private void AddPointCloud(
        string name,
        Geometry geo,
        Color4 tint,
        string effectName
    )
    {
        var world = _worldDataProvider!.World;
        var node = world.CreatePointCloudNode(name);
        _root!.AddChild(node);

        node.Geometry = geo;
        node.Color = tint;
        node.RenderSpace = _fixedSize ? RenderSpace.Screen : RenderSpace.World;
        node.Size = _globalPointSize;

        var entry = new PointCloudEntry(name, node, geo);
        entry.SetEffect(PointEffects.IndexOf(effectName));
        _pointClouds.Add(entry);
        _engine!.Add(geo);
    }

    // ------------------------------------------------------------------
    // Point generators
    // ------------------------------------------------------------------

    private Geometry GenerateSphere(int count, float radius, Vector3 center)
    {
        var geo = new Geometry();
        geo.Vertices.Capacity = count;
        geo.VertexColors.Capacity = count;
        var rng = new Random(42);
        for (int i = 0; i < count; i++)
        {
            // Uniform sphere distribution using rejection sampling
            Vector3 p;
            do
            {
                p = new Vector3(
                    (float)(rng.NextDouble() * 2 - 1),
                    (float)(rng.NextDouble() * 2 - 1),
                    (float)(rng.NextDouble() * 2 - 1)
                );
            } while (p.LengthSquared() > 1f || p.LengthSquared() < 0.001f);

            p = Vector3.Normalize(p) * radius;
            float brightness = 0.5f + 0.5f * (p.Y / radius); // gradient by height
            geo.Vertices.Add((center + p).ToVector4(1));
            geo.VertexColors.Add(new Vector4(brightness, brightness, 1f, 1f));
        }
        return geo;
    }

    private Geometry GenerateHelix(int count, float radius, float height, int turns, Vector3 center)
    {
        var geo = new Geometry();
        geo.Vertices.Capacity = count;
        geo.VertexColors.Capacity = count;
        for (int i = 0; i < count; i++)
        {
            float t = (float)i / count;
            float angle = t * turns * MathF.PI * 2f;
            float y = t * height - height * 0.5f;
            float r = radius * (0.5f + 0.5f * MathF.Sin(t * MathF.PI)); // taper at ends
            geo.Vertices.Add(
                (center + new Vector3(MathF.Cos(angle) * r, y, MathF.Sin(angle) * r)).ToVector4(1)
            );
            geo.VertexColors.Add(new Vector4(t, 0.5f, 1f - t, 1f));
        }
        return geo;
    }

    private Geometry GenerateRandomCluster(int count, float extent, Vector3 center)
    {
        var geo = new Geometry();
        var rng = new Random(123);
        for (int i = 0; i < count; i++)
        {
            // Gaussian-ish distribution via sum of uniform randoms
            float Gauss() =>
                (float)(rng.NextDouble() + rng.NextDouble() + rng.NextDouble()) / 3f * 2f - 1f;
            var p = new Vector3(Gauss(), Gauss(), Gauss()) * extent;
            float d = p.Length() / extent;
            geo.Vertices.Add((center + p).ToVector4(1));
            geo.VertexColors.Add(new Vector4(0.5f + d * 0.5f, 1f - d, 0.3f, 1f));
        }
        return geo;
    }

    private static Geometry GenerateGrid(int count, float width, float depth, Vector3 center)
    {
        int side = (int)MathF.Sqrt(count);
        var geo = new Geometry();
        geo.Vertices.Capacity = side * side;
        for (int iz = 0; iz < side; iz++)
        {
            for (int ix = 0; ix < side; ix++)
            {
                float u = (float)ix / (side - 1) - 0.5f;
                float v = (float)iz / (side - 1) - 0.5f;
                geo.Vertices.Add((center + new Vector3(u * width, 0, v * depth)).ToVector4(1));
            }
        }
        return geo;
    }

    // ------------------------------------------------------------------
    // Render loop
    // ------------------------------------------------------------------

    public void Render(int width, int height)
    {
        if (_engine is null || _renderContext is null || _worldDataProvider is null)
            return;
        if (_imGuiRenderer is null)
            return;

        // Delta time
        if (_lastTimestamp == 0)
            _lastTimestamp = Stopwatch.GetTimestamp();
        float dt = (float)(Stopwatch.GetTimestamp() - _lastTimestamp) / Stopwatch.Frequency;
        _lastTimestamp = Stopwatch.GetTimestamp();

        _imGuiRenderer.BeginFrame(new Vector2(width, height));
        DrawUI(
            _renderContext.FinalOutputTexture,
            width / _imGuiRenderer.DisplayScale,
            height / _imGuiRenderer.DisplayScale
        );
        _imGuiRenderer.EndFrame();

        _orbitController?.Update(dt);

        // Only a few parameters change on the CPU. The points stay on the GPU
        foreach (var entry in _pointClouds)
        {
            entry.Animate(dt);
        }

        // Render context setup
        _renderContext!.Update(_viewportSize, _camera);

        // 3D render (offscreen)
        _engine.BeginFrame();
        var cmdBuf = _engine.RenderOffscreen(
            _renderContext,
            _worldDataProvider,
            ViewportTextureName
        );

        // ImGui composite to swapchain
        var swapchainTex = _context.GetCurrentSwapchainTexture();
        if (swapchainTex.Empty)
        {
            // The window is minimized: finish the recorded work without presenting it
            _engine.Submit(cmdBuf, TextureHandle.Null);
            return;
        }
        _imGuiFramebuffer.Colors[0].Texture = swapchainTex;
        using var s1 = _imGuiDeps.PushTextureScoped(_renderContext.FinalOutputTexture);

        _imGuiRenderer.Render(cmdBuf, _imGuiPass, _imGuiFramebuffer, _imGuiDeps);

        _engine.Submit(cmdBuf, swapchainTex);
    }

    // ------------------------------------------------------------------
    // GPU Picking
    // ------------------------------------------------------------------

    private void Pick(int x, int y)
    {
        if (_renderContext?.ResourceSet is null || _worldDataProvider is null)
            return;
        _engine!.CreatePickingRequest(
            _renderContext,
            new Vector2(x, y),
            response =>
            {
                // Deselect previous
                if (_selectedEntity.Valid)
                    _selectedEntity.Remove<BorderHighlightOverlay>();
                if (response.TryGetPickingResult(out var result))
                {
                    _pickedEntityId = (int)result.Entity.Id;
                    _pickedInstanceIdx = result.InstanceId;

                    Debug.Assert(
                        _worldDataProvider.World.Id == result.Entity.WorldId,
                        "Picked world ID does not match current world"
                    );
                    _selectedEntity = result.Entity;

                    if (_selectedEntity.Valid)
                    {
                        _selectedEntity.Set(BorderHighlightOverlay.Default);
                    }
                }
            }
        );
    }

    // ------------------------------------------------------------------
    // ImGui UI
    // ------------------------------------------------------------------

    private void DrawUI(TextureHandle offscreenTex, float displayW, float displayH)
    {
        const float panelWidth = 320f;
        float menuH = Gui.GetFrameHeight();
        float panelY = menuH;
        float panelH = displayH - menuH;
        float viewportW = displayW - panelWidth;

        // Main menu bar
        if (Gui.BeginMainMenuBar())
        {
            if (Gui.BeginMenu("File"))
            {
                Gui.MenuItem("Exit");
                Gui.EndMenu();
            }
            Gui.EndMainMenuBar();
        }

        // 3D Viewport
        _viewport?.Draw(offscreenTex, new Vector2(0, panelY), new Vector2(viewportW, panelH));
        // Keep the offscreen target and aspect ratio in sync with the measured size.
        if (_viewport is not null)
        {
            var measured = _viewport.ViewportSize;
            if (measured.Width > 0 && measured.Height > 0)
                _viewportSize = measured;
        }

        // Control panel
        DrawControlPanel(new Vector2(viewportW, panelY), new Vector2(panelWidth, panelH));
    }

    private void DrawControlPanel(Vector2 pos, Vector2 size)
    {
        var flags =
            ImGuiNET.ImGuiWindowFlags.NoResize
            | ImGuiNET.ImGuiWindowFlags.NoMove
            | ImGuiNET.ImGuiWindowFlags.NoCollapse
            | ImGuiNET.ImGuiWindowFlags.NoBringToFrontOnFocus;

        Gui.SetNextWindowPos(pos);
        Gui.SetNextWindowSize(size);
        Gui.Begin("Controls##Panel", flags);

        // --- Global settings ---
        if (Gui.CollapsingHeader("Global Settings", ImGuiNET.ImGuiTreeNodeFlags.DefaultOpen))
        {
            var range = _fixedSize ? (1f, 5f) : (0.1f, 0.5f);
            if (Gui.SliderFloat("Point Size", ref _globalPointSize, range.Item1, range.Item2))
                ApplyGlobalPointSize();
            if (Gui.Checkbox("Fixed Size (no perspective scaling)", ref _fixedSize))
            {
                _globalPointSize = _fixedSize ? 2 : 0.1f; // reset to default when toggling
                ApplyGlobalPointSize();
            }
            // Camera position
            var camPos = _camera.Position;
            Gui.Text($"Camera: ({camPos.X:F1}, {camPos.Y:F1}, {camPos.Z:F1})");
        }

        Gui.Separator();

        // --- Picking result ---
        if (Gui.CollapsingHeader("Picking", ImGuiNET.ImGuiTreeNodeFlags.DefaultOpen))
        {
            if (_selectedEntity.Valid)
            {
                string name = "Unknown";
                foreach (var pc in _pointClouds)
                {
                    if (pc.Node.Entity == _selectedEntity)
                    {
                        name = pc.Name;
                        break;
                    }
                }
                Gui.Text($"Selected: {name}");
                Gui.Text($"Entity ID: {_pickedEntityId}");
                Gui.Text($"Instance Idx: {_pickedInstanceIdx}");

                if (_selectedEntity.TryGet<PointDrawInfo>(out var pc2))
                    Gui.Text($"Point Count: {pc2.PointCount}");
            }
            else
            {
                Gui.TextDisabled("Click in the viewport to pick a point cloud.");
            }
        }

        Gui.Separator();

        // --- Per-cloud controls ---
        if (Gui.CollapsingHeader("Point Clouds", ImGuiNET.ImGuiTreeNodeFlags.DefaultOpen))
        {
            for (int i = 0; i < _pointClouds.Count; i++)
            {
                var entry = _pointClouds[i];
                Gui.PushID(i);

                bool enabled = entry.Node.Enabled;
                if (Gui.Checkbox($"##en{i}", ref enabled))
                    entry.Node.Enabled = enabled;
                Gui.SameLine();

                bool selected = _selectedEntity.Valid && entry.Node.Entity == _selectedEntity;
                if (selected)
                    Gui.PushStyleColor(ImGuiNET.ImGuiCol.Text, new Vector4(1, 1, 0, 1));

                bool open = Gui.TreeNodeEx(entry.Name, ImGuiNET.ImGuiTreeNodeFlags.None);

                if (selected)
                    Gui.PopStyleColor();

                if (Gui.IsItemClicked(ImGuiNET.ImGuiMouseButton.Left))
                {
                    if (_selectedEntity.Valid)
                        _selectedEntity.Remove<BorderHighlightOverlay>();
                    _selectedEntity = entry.Node.Entity;
                    if (_selectedEntity.Valid)
                        _selectedEntity.Set(BorderHighlightOverlay.Default);
                }

                if (open)
                {
                    Gui.Text($"Points: {entry.Points.Vertices.Count}");
                    var color = entry.Node.Color;
                    var tint = new Vector3(color.Red, color.Green, color.Blue);
                    if (Gui.ColorEdit3("Tint", ref tint))
                    {
                        entry.Node.Color = new Color4(tint.X, tint.Y, tint.Z, 1f);
                    }

                    // Compute shader
                    int effect = entry.EffectIndex;
                    if (Gui.Combo("Effect", ref effect, PointEffects.Names, PointEffects.Names.Length))
                    {
                        entry.SetEffect(effect);
                    }
                    Gui.TextWrapped(PointEffects.All[entry.EffectIndex].Description);
                    if (entry.Node.Compute is not null)
                    {
                        Gui.SliderFloat("Speed", ref entry.Speed, 0f, 3f);
                        Gui.SliderFloat("Strength", ref entry.Strength, 0f, 2f);
                    }

                    // Material type combo
                    if (
                        Gui.Combo(
                            "Material",
                            ref entry.MaterialNameIndex,
                            _materialTypes,
                            _materialTypes.Length
                        )
                    )
                    {
                        entry.Node.Entity.Update<PointDrawInfo>(
                            (ref PointDrawInfo x) =>
                                x.PointMaterialTypeName = _materialTypes[entry.MaterialNameIndex]
                        );
                    }

                    Gui.TreePop();
                }
                Gui.PopID();
            }
        }

        Gui.Separator();

        // --- Stats ---
        if (Gui.CollapsingHeader("Statistics", ImGuiNET.ImGuiTreeNodeFlags.DefaultOpen))
        {
            int totalPoints = 0;
            foreach (var pc in _pointClouds)
                if (pc.Node.Enabled)
                    totalPoints += pc.Points.Vertices.Count;
            Gui.Text($"Total active points: {totalPoints:N0}");
            Gui.Text($"Point cloud entities: {_pointClouds.Count}");

            var streams = _worldDataProvider?.PointDrawStreams;
            if (streams is not null)
            {
                int streamCount = 0;
                uint drawCount = 0;
                foreach (var s in streams.AllStreams)
                {
                    ++streamCount;
                    drawCount += s.Count;
                }
                Gui.Text($"Point draw streams: {streamCount}");
                Gui.Text($"Point draw commands: {drawCount}");
            }
        }

        Gui.End();
    }

    private void ApplyGlobalPointSize()
    {
        foreach (var entry in _pointClouds)
        {
            entry.Node.Entity.Update<PointDrawInfo>(
                (ref PointDrawInfo x) =>
                {
                    x.RenderSpace = _fixedSize ? RenderSpace.Screen : RenderSpace.World;
                    x.PointSize = _globalPointSize;
                }
            );
        }
    }

    // ------------------------------------------------------------------
    // Camera input forwarding
    // ------------------------------------------------------------------

    public void OnKeyboardInput(bool w, bool s, bool a, bool d, bool space, bool ctrl, bool shift)
    {
        // Orbit controller doesn't use keyboard, but reserve for future FP mode
    }

    // ------------------------------------------------------------------
    // Dispose
    // ------------------------------------------------------------------

    private bool _disposed;

    private void Dispose(bool disposing)
    {
        if (!_disposed && disposing)
        {
            _imGuiRenderer?.Dispose();
            _worldDataProvider?.Dispose();
            _renderContext?.Teardown();
            foreach (var entry in _pointClouds)
            {
                entry.Dispose();
            }
            _engine?.Dispose();
            _disposed = true;
        }
    }

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }
}

/// <summary>
/// Tracks a single point cloud entity for the demo UI.
/// </summary>
internal sealed class PointCloudEntry : IDisposable
{
    private readonly Vector4 _bounds;
    private PointCompute? _compute;
    private float _phase;

    public string Name { get; }
    public PointCloudNode Node { get; }
    public Geometry Points { get; }

    /// <summary>Gets the index in <see cref="PointEffects.All"/>.</summary>
    public int EffectIndex { get; private set; }

    // Fields, since ImGui changes them by reference
    public int MaterialNameIndex; // Starts with "Default"
    public float Speed;
    public float Strength;

    public PointCloudEntry(string name, PointCloudNode node, Geometry points)
    {
        Name = name;
        Node = node;
        Points = points;

        var min = new Vector3(float.MaxValue);
        var max = new Vector3(float.MinValue);
        for (int i = 0; i < points.Vertices.Count; i++)
        {
            var p = points.Vertices[i].AsVector3();
            min = Vector3.Min(min, p);
            max = Vector3.Max(max, p);
        }
        var size = max - min;
        _bounds = new Vector4((min + max) / 2, MathF.Max(size.X, MathF.Max(size.Y, size.Z)) / 2);
    }

    /// <summary>
    /// Selects the compute shader. All clouds share the shaders, but each one has its own
    /// <see cref="PointCompute"/>, since their geometries differ.
    /// </summary>
    public void SetEffect(int index)
    {
        var effect = PointEffects.All[index];
        EffectIndex = index;
        Speed = effect.Speed;
        Strength = effect.Strength;
        if (effect.Shader is null)
        {
            Node.Compute = null;
            return;
        }
        _compute ??= new PointCompute(effect.Shader) { Parameter0 = _bounds };
        _compute.Shader = effect.Shader;
        Node.Compute = _compute;
    }

    public void Animate(float deltaTime)
    {
        _phase += deltaTime * Speed; // Changing the speed must not make the points jump
        if (_compute is not null)
        {
            _compute.Parameter1 = new Vector4(_phase, Strength, 0, 0);
        }
    }

    public void Dispose()
    {
        _compute?.Dispose();
    }
}
