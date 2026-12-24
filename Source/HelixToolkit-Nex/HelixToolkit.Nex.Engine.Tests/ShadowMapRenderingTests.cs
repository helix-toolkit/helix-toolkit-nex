using System.Runtime.InteropServices;
using HelixToolkit.Nex.Engine.Cameras;
using HelixToolkit.Nex.Engine.Components;
using HelixToolkit.Nex.Geometries;
using HelixToolkit.Nex.Graphics.Vulkan;
using HelixToolkit.Nex.Maths;
using HelixToolkit.Nex.Rendering;
using HelixToolkit.Nex.Rendering.Components;
using HelixToolkit.Nex.Scene;
using HelixToolkit.Nex.Shaders.Frag;
using TextureHandle = HelixToolkit.Nex.Handle<HelixToolkit.Nex.Graphics.Texture>;

namespace HelixToolkit.Nex.Engine.Tests;

/// <summary>
/// End-to-end cascaded shadow map tests on a real (headless) Vulkan device: a cube floats above a
/// ground plane under a directional light, and the ground pixel under the cube must be darker than a
/// lit ground pixel only when shadows are on and the cube casts them.
/// </summary>
[TestClass]
[TestCategory("GPURequired")]
[TestCategory("Integration")]
public class ShadowMapRenderingTests
{
    private const int ImageSize = 128;
    private static readonly Vector3 LightDirection = Vector3.Normalize(new Vector3(0.2f, -1f, 0.1f));
    private static readonly Vector3 CubeCenter = new(0, 3, 0);
    private static readonly Vector3 LitGroundPoint = new(-5, 0, 4);

    private static IContext? _context;

    [ClassInitialize]
    public static void ClassInit(TestContext context)
    {
        _context = VulkanBuilder.CreateHeadless(
            new VulkanContextConfig { TerminateOnValidationError = true, EnableValidation = false }
        );
    }

    [ClassCleanup]
    public static void ClassCleanup()
    {
        _context?.Dispose();
    }

    private sealed class Scene : IDisposable
    {
        public required Engine Engine { get; init; }
        public required RenderContext RenderContext { get; init; }
        public required WorldDataProvider World { get; init; }
        public required MeshNode Cube { get; init; }
        public required PerspectiveCamera Camera { get; init; }
        public required TextureResource Target { get; init; }
        public required int Width { get; init; }
        public required int Height { get; init; }

        public void Dispose()
        {
            _context!.WaitAll();
            Target.Dispose();
            World.Dispose();
            RenderContext.Teardown();
            Engine.Dispose();
        }
    }

    private static Scene CreateScene(bool withShadowMapNode, int width = ImageSize, int height = ImageSize)
    {
        var ctx = _context!;
        var builder = EngineBuilder
            .Create(ctx)
            .WithDefaultNodes(false)
            .WithTransparent(TransparentMode.None)
            .RenderToCustomTarget(Format.RGBA_UN8);
        if (withShadowMapNode)
        {
            builder.WithShadowMap();
        }
        var engine = builder.Build();

        var rc = engine.CreateRenderContext();
        rc.Initialize();
        var world = engine.CreateWorldDataProvider();
        world.Initialize();

        var materials = engine.ResourceManager.PBRPropertyManager;
        var grey = materials.Create(PBRShadingMode.PBR);
        grey.Properties.Albedo = new Vector3(0.8f);
        grey.Properties.Roughness = 1f;
        grey.Properties.Metallic = 0f;
        grey.Properties.Ao = 1f;
        grey.Properties.Opacity = 1f;
        grey.NotifyUpdated();

        var root = new Node(world.World, "Root");

        var groundBuilder = new MeshBuilder(true, true, true);
        groundBuilder.AddBox(Vector3.Zero, 30, 0.2f, 30);
        var groundGeometry = groundBuilder.ToMesh().ToGeometry();
        engine.Add(groundGeometry);
        var ground = new MeshNode(world.World, "Ground")
        {
            Transform = new Transform { Translation = new Vector3(0, -0.1f, 0) },
        };
        ground.Entity.Set(new MeshDrawInfo(groundGeometry, grey));
        root.AddChild(ground);

        var cubeBuilder = new MeshBuilder(true, true, true);
        cubeBuilder.AddBox(Vector3.Zero, 2, 2, 2);
        var cubeGeometry = cubeBuilder.ToMesh().ToGeometry();
        engine.Add(cubeGeometry);
        var cube = new MeshNode(world.World, "Cube")
        {
            Transform = new Transform { Translation = CubeCenter },
        };
        cube.Entity.Set(new MeshDrawInfo(cubeGeometry, grey));
        root.AddChild(cube);

        var light = new Node(world.World, "Sun") { Transform = new Transform() };
        light.Entity.Set(
            new DirectionalLightInfo
            {
                Direction = LightDirection,
                Color = new Color4(1f, 1f, 1f, 1f),
                Intensity = 3f,
            }
        );
        root.AddChild(light);

        var camera = new PerspectiveCamera
        {
            Position = new Vector3(0, 12, 12),
            Target = Vector3.Zero,
            FarPlane = 200,
        };
        var target = ctx.CreateRenderTarget2D(Format.RGBA_UN8, (uint)width, (uint)height, debugName: "ShadowTestTarget");
        return new Scene
        {
            Engine = engine,
            RenderContext = rc,
            World = world,
            Cube = cube,
            Camera = camera,
            Target = target,
            Width = width,
            Height = height,
        };
    }

    private static byte[] Render(Scene scene, int frames = 4)
    {
        for (var i = 0; i < frames; ++i)
        {
            scene.RenderContext.Update(new Size(scene.Width, scene.Height), scene.Camera);
            scene.Engine.BeginFrame();
            var cmd = scene.Engine.RenderOffscreen(scene.RenderContext, scene.World, scene.Target);
            scene.Engine.Submit(cmd, TextureHandle.Null);
        }
        _context!.WaitAll();

        var pixels = new byte[scene.Width * scene.Height * 4];
        var handle = GCHandle.Alloc(pixels, GCHandleType.Pinned);
        try
        {
            var result = _context.Download(
                scene.Target,
                new TextureRangeDesc { Dimensions = new Dimensions((uint)scene.Width, (uint)scene.Height, 1) },
                handle.AddrOfPinnedObject(),
                (uint)pixels.Length
            );
            Assert.AreEqual(ResultCode.Ok, result, "Readback of the render target failed.");
        }
        finally
        {
            handle.Free();
        }
        return pixels;
    }

    /// <summary>
    /// Average luminance of a 3x3 pixel block around the screen projection of a world point.
    /// </summary>
    private static float Luminance(Scene scene, byte[] pixels, Vector3 worldPoint)
    {
        var camera = scene.RenderContext.CameraParams;
        var clip = Vector4.Transform(new Vector4(worldPoint, 1), camera.ViewProjection);
        var ndc = new Vector2(clip.X, clip.Y) / clip.W;
        // The viewport flips Y: NDC +Y maps to row 0.
        var x = (int)((ndc.X * 0.5f + 0.5f) * scene.Width);
        var y = (int)((0.5f - ndc.Y * 0.5f) * scene.Height);
        Assert.IsTrue(x > 1 && x < scene.Width - 2 && y > 1 && y < scene.Height - 2, $"{worldPoint} projects off screen ({x}, {y}).");

        var sum = 0f;
        for (var dy = -1; dy <= 1; ++dy)
        {
            for (var dx = -1; dx <= 1; ++dx)
            {
                var i = ((y + dy) * scene.Width + (x + dx)) * 4;
                sum += 0.2126f * pixels[i] + 0.7152f * pixels[i + 1] + 0.0722f * pixels[i + 2];
            }
        }
        return sum / 9f;
    }

    /// <summary>
    /// Where the light ray through the cube center hits the ground (y = 0).
    /// </summary>
    private static Vector3 ShadowGroundPoint()
    {
        var s = -CubeCenter.Y / LightDirection.Y;
        return CubeCenter + LightDirection * s;
    }

    [TestMethod]
    public void ShadowMapNode_GroundUnderCube_IsShadowed()
    {
        using var scene = CreateScene(withShadowMapNode: true);
        var pixels = Render(scene);

        var lit = Luminance(scene, pixels, LitGroundPoint);
        var shadowed = Luminance(scene, pixels, ShadowGroundPoint());

        Assert.IsTrue(lit > 20f, $"The lit ground should be bright (luminance {lit}).");
        Assert.IsTrue(
            shadowed < lit * 0.5f,
            $"The ground under the cube should be in shadow: shadowed {shadowed}, lit {lit}."
        );
        Assert.IsTrue(scene.RenderContext.ShadowMap.ActiveCascadeCount > 0, "Cascades should be active.");

        // No self-shadowing acne: unoccluded ground is as bright with shadows on as with them off.
        scene.RenderContext.ShadowMap.Enabled = false;
        var unshadowedPixels = Render(scene);
        var litWithoutShadows = Luminance(scene, unshadowedPixels, LitGroundPoint);
        Assert.AreEqual(
            litWithoutShadows,
            lit,
            litWithoutShadows * 0.05f,
            $"Shadow acne: lit ground {lit} with shadows vs {litWithoutShadows} without."
        );
    }

    [TestMethod]
    public void ShadowMapDisabledInConfig_GroundUnderCube_IsLit()
    {
        using var scene = CreateScene(withShadowMapNode: true);
        scene.RenderContext.ShadowMap.Enabled = false;
        var pixels = Render(scene);

        var lit = Luminance(scene, pixels, LitGroundPoint);
        var underCube = Luminance(scene, pixels, ShadowGroundPoint());

        Assert.IsTrue(
            underCube > lit * 0.8f,
            $"With shadows disabled the ground under the cube should be lit: {underCube}, lit {lit}."
        );
    }

    [TestMethod]
    public void CubeWithCastShadowOff_GroundUnderCube_IsLit()
    {
        using var scene = CreateScene(withShadowMapNode: true);
        scene.Cube.CastShadow = false;
        var pixels = Render(scene);

        var lit = Luminance(scene, pixels, LitGroundPoint);
        var underCube = Luminance(scene, pixels, ShadowGroundPoint());

        Assert.IsTrue(
            underCube > lit * 0.8f,
            $"A mesh that does not cast shadows must not darken the ground: {underCube}, lit {lit}."
        );
    }

    [TestMethod]
    public void WithoutShadowMapNode_RendersUnshadowed()
    {
        using var scene = CreateScene(withShadowMapNode: false);
        var pixels = Render(scene);

        var lit = Luminance(scene, pixels, LitGroundPoint);
        var underCube = Luminance(scene, pixels, ShadowGroundPoint());

        Assert.IsTrue(lit > 20f, $"The ground should be lit (luminance {lit}).");
        Assert.IsTrue(underCube > lit * 0.8f, $"No shadow without the node: {underCube}, lit {lit}.");
        Assert.AreEqual(0, scene.RenderContext.ShadowMap.ActiveCascadeCount);
    }

    [TestMethod]
    public void ShadowMapNode_CameraCullStillCullsAfterShadowCull()
    {
        // The cube is visible to the light but behind the camera: the shadow cull marks it visible,
        // then the camera cull must hide it again, while its shadow still lands on the ground.
        using var scene = CreateScene(withShadowMapNode: true);
        scene.Camera.Position = new Vector3(0, 2.5f, -1.5f);
        scene.Camera.Target = new Vector3(0, 0, -8);
        scene.Cube.Transform = new Transform { Translation = new Vector3(0, 3, 0) };
        var pixels = Render(scene);

        // The cube's shadow ground point (0.6, 0, 0.3) is behind this camera too; a lit ground point in
        // front of the camera must stay unshadowed and bright.
        var front = Luminance(scene, pixels, new Vector3(0, 0, -6));
        Assert.IsTrue(front > 20f, $"Ground in front of the camera should be lit (luminance {front}).");
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void NonCullableInstancedCaster_IsDrawnAndCastsShadow(bool cameraCulling)
    {
        // Non-cullable instancing has no visible-index buffer: every cull (shadow cascades, the
        // pass-through restore and the camera cull) must restore its full instance count after the
        // reset to 0, or the mesh vanishes from both the shadow map and the main view.
        using var scene = CreateScene(withShadowMapNode: true);
        var cullNode = scene.Engine.GetRenderNode<Rendering.ComputeNodes.FrustumCullNode>();
        Assert.IsNotNull(cullNode, "The default pipeline should contain a FrustumCullNode.");
        cullNode.Enabled = cameraCulling;

        var red = scene.Engine.ResourceManager.PBRPropertyManager.Create(PBRShadingMode.PBR);
        red.Properties.Albedo = new Vector3(0.9f, 0.05f, 0.05f);
        red.Properties.Roughness = 1f;
        red.Properties.Metallic = 0f;
        red.Properties.Ao = 1f;
        red.Properties.Opacity = 1f;
        red.NotifyUpdated();
        scene.Cube.MaterialProperties = red;
        scene.Cube.Instancing = scene.Engine.ResourceManager.InstancingManager.Create(
            isDynamic: false,
            "NonCullableCube",
            [Instancing.Identity]
        );
        scene.Cube.Cullable = false;

        var pixels = Render(scene);

        // The cube is drawn: its top face is red.
        var top = CubeCenter + new Vector3(0, 1, 0);
        var (r, g) = RedGreen(scene, pixels, top);
        Assert.IsTrue(r > 2f * g && r > 20f, $"The instanced cube should be drawn (red {r}, green {g}).");

        // The cube is in the shadow map: the ground under it is dark.
        var lit = Luminance(scene, pixels, LitGroundPoint);
        var shadowed = Luminance(scene, pixels, ShadowGroundPoint());
        Assert.IsTrue(
            shadowed < lit * 0.5f,
            $"The instanced cube should cast a shadow: shadowed {shadowed}, lit {lit}."
        );
    }

    private static (float Red, float Green) RedGreen(Scene scene, byte[] pixels, Vector3 worldPoint)
    {
        var clip = Vector4.Transform(new Vector4(worldPoint, 1), scene.RenderContext.CameraParams.ViewProjection);
        var ndc = new Vector2(clip.X, clip.Y) / clip.W;
        var x = (int)((ndc.X * 0.5f + 0.5f) * scene.Width);
        var y = (int)((0.5f - ndc.Y * 0.5f) * scene.Height);
        var i = (y * scene.Width + x) * 4;
        return (pixels[i], pixels[i + 1]);
    }

    [TestMethod]
    public void Softness_WidensPenumbra_WithoutSelfShadowing()
    {
        // The cube's shadow spans x in [-0.6, 1.8] on the ground (its bottom face at y = 2 is shifted
        // by 0.4 along the light). This point is 0.25 inside the -x edge: fully shadowed when hard,
        // partly lit when the edge is blurred over a 0.6 radius.
        var nearEdge = new Vector3(-0.35f, 0f, 0.3f);
        using var scene = CreateScene(withShadowMapNode: true, width: 256, height: 256);
        var shadows = scene.RenderContext.ShadowMap;

        shadows.Softness = 0f;
        var hardPixels = Render(scene);
        var lit = Luminance(scene, hardPixels, LitGroundPoint);
        var hardEdge = Luminance(scene, hardPixels, nearEdge);

        shadows.Softness = 0.6f;
        shadows.FilterSamples = 32;
        var softPixels = Render(scene);
        var softEdge = Luminance(scene, softPixels, nearEdge);
        var softCenter = Luminance(scene, softPixels, ShadowGroundPoint());
        var softLit = Luminance(scene, softPixels, LitGroundPoint);

        Assert.IsTrue(hardEdge < lit * 0.5f, $"Hard shadow should cover the point: {hardEdge}, lit {lit}.");
        Assert.IsTrue(
            softEdge > hardEdge + lit * 0.08f,
            $"Soft shadow should partly light the point near the edge: soft {softEdge}, hard {hardEdge}, lit {lit}."
        );
        Assert.IsTrue(softCenter < lit * 0.5f, $"The shadow center should stay dark: {softCenter}, lit {lit}.");
        Assert.AreEqual(lit, softLit, lit * 0.05f, $"Wide filter must not self-shadow lit ground: {softLit} vs {lit}.");
    }

    private static byte[] Download(TextureResource target, int width, int height)
    {
        var pixels = new byte[width * height * 4];
        var handle = GCHandle.Alloc(pixels, GCHandleType.Pinned);
        try
        {
            var result = _context!.Download(
                target,
                new TextureRangeDesc { Dimensions = new Dimensions((uint)width, (uint)height, 1) },
                handle.AddrOfPinnedObject(),
                (uint)pixels.Length
            );
            Assert.AreEqual(ResultCode.Ok, result, "Readback of the render target failed.");
        }
        finally
        {
            handle.Free();
        }
        return pixels;
    }

    private static int CountDifferentPixels(byte[] a, byte[] b, int tolerance)
    {
        var count = 0;
        for (var i = 0; i < a.Length; i += 4)
        {
            if (
                Math.Abs(a[i] - b[i]) > tolerance
                || Math.Abs(a[i + 1] - b[i + 1]) > tolerance
                || Math.Abs(a[i + 2] - b[i + 2]) > tolerance
            )
            {
                ++count;
            }
        }
        return count;
    }

    [TestMethod]
    public void SeveralRenderContextsPerSubmit_WithShadows_EachMatchesItsOwnRender()
    {
        // Several viewports recorded into one command buffer (like the ImGui editor sample) advance
        // every per-render constant ring (frame constants, cull views, shadow cascades) several times
        // per submit. Each viewport must still render with its own camera and shadows, exactly as when
        // it is rendered alone. Large, with a wide shadow filter, so the GPU is likely still busy with
        // one viewport while the CPU records the next: a ring slot reused too early then shows up as a
        // wrong image. (The mock-backend ring tests reproduce the overwrite deterministically.)
        using var scene = CreateScene(withShadowMapNode: true, width: 1024, height: 1024);
        scene.RenderContext.ShadowMap.Softness = 0.3f;
        scene.RenderContext.ShadowMap.FilterSamples = 64;
        var cameras = new[]
        {
            scene.Camera,
            new PerspectiveCamera { Position = new Vector3(12, 10, 2), Target = Vector3.Zero, FarPlane = 200 },
            new PerspectiveCamera { Position = new Vector3(-8, 14, -8), Target = Vector3.Zero, FarPlane = 200 },
        };
        var contexts = new RenderContext[cameras.Length];
        var targets = new TextureResource[cameras.Length];
        contexts[0] = scene.RenderContext;
        targets[0] = scene.Target;
        for (var i = 1; i < cameras.Length; ++i)
        {
            contexts[i] = scene.Engine.CreateRenderContext();
            contexts[i].Initialize();
            contexts[i].ShadowMap.Softness = scene.RenderContext.ShadowMap.Softness;
            contexts[i].ShadowMap.FilterSamples = scene.RenderContext.ShadowMap.FilterSamples;
            targets[i] = _context!.CreateRenderTarget2D(
                Format.RGBA_UN8,
                (uint)scene.Width,
                (uint)scene.Height,
                debugName: $"ShadowTestTarget{i}"
            );
        }
        try
        {
            var size = new Size(scene.Width, scene.Height);

            // References: each viewport alone, one render per submit.
            var references = new byte[cameras.Length][];
            for (var v = 0; v < cameras.Length; ++v)
            {
                for (var f = 0; f < 4; ++f)
                {
                    contexts[v].Update(size, cameras[v]);
                    scene.Engine.BeginFrame();
                    var cmd = scene.Engine.RenderOffscreen(contexts[v], scene.World, targets[v]);
                    scene.Engine.Submit(cmd, TextureHandle.Null);
                }
                _context!.WaitAll();
                references[v] = Download(targets[v], scene.Width, scene.Height);
                Assert.IsTrue(contexts[v].ShadowMap.ActiveCascadeCount > 0, $"Viewport {v} should render shadows.");
            }
            for (var v = 1; v < cameras.Length; ++v)
            {
                var distinct = CountDifferentPixels(references[0], references[v], 8);
                Assert.IsTrue(
                    distinct > scene.Width * scene.Height / 40,
                    $"Camera {v} should see a different image than camera 0 ({distinct} pixels differ)."
                );
            }

            // All viewports in one command buffer per submit, several frames in flight.
            for (var f = 0; f < 6; ++f)
            {
                scene.Engine.BeginFrame();
                ICommandBuffer? cmd = null;
                for (var v = 0; v < cameras.Length; ++v)
                {
                    contexts[v].Update(size, cameras[v]);
                    cmd = scene.Engine.RenderOffscreen(contexts[v], scene.World, targets[v], cmd);
                }
                scene.Engine.Submit(cmd!, TextureHandle.Null);
            }
            _context!.WaitAll();

            for (var v = 0; v < cameras.Length; ++v)
            {
                var pixels = Download(targets[v], scene.Width, scene.Height);
                var different = CountDifferentPixels(references[v], pixels, 4);
                Assert.IsTrue(
                    different <= scene.Width * scene.Height / 200,
                    $"Viewport {v} differs from its own render in {different} pixels."
                );
            }
        }
        finally
        {
            _context!.WaitAll();
            for (var i = 1; i < cameras.Length; ++i)
            {
                targets[i].Dispose();
                contexts[i].Teardown();
            }
        }
    }

    /// <summary>
    /// Measures the GPU time of a 1920x1080 frame whose ground fills the view, for each shadow filter
    /// setting. Prints the median frame time; asserts only that timestamps were read.
    /// </summary>
    [TestMethod]
    [TestCategory("Benchmark")]
    public void Benchmark_ShadowFilterCost_1080p()
    {
        using var scene = CreateScene(withShadowMapNode: true, width: 1920, height: 1080);
        scene.Camera.Position = new Vector3(0, 6, 7);
        scene.Camera.Target = new Vector3(0, 0, 0);
        var shadows = scene.RenderContext.ShadowMap;
        var ctx = _context!;
        Assert.AreEqual(ResultCode.Ok, ctx.CreateQueryPool(2, out var pool, "ShadowBenchmark"));
        using var _ = pool;
        var periodMs = ctx.GetTimestampPeriodToMs();

        (string Name, Action Apply)[] configs =
        [
            ("Shadows off", () => shadows.Enabled = false),
            ("Hard (1 tap)", () => { shadows.Enabled = true; shadows.Softness = 0f; }),
            ("16 taps r0.02", () => { shadows.Softness = 0.02f; shadows.FilterSamples = 16; }),
            ("16 taps r0.05", () => shadows.Softness = 0.05f),
            ("16 taps r0.1", () => shadows.Softness = 0.1f),
            ("8 taps r0.3", () => { shadows.Softness = 0.3f; shadows.FilterSamples = 8; }),
            ("16 taps r0.3", () => shadows.FilterSamples = 16),
            ("32 taps r0.3", () => shadows.FilterSamples = 32),
            ("64 taps r0.3", () => shadows.FilterSamples = 64),
        ];

        var report = new System.Text.StringBuilder();
        report.AppendLine($"GPU frame time at {scene.Width}x{scene.Height} (median of 40 frames):");
        var stamps = new ulong[2];
        foreach (var (name, apply) in configs)
        {
            apply();
            Render(scene, frames: 5); // warm up: pipelines, resources, caches
            var times = new List<double>();
            for (var i = 0; i < 40; ++i)
            {
                scene.RenderContext.Update(new Size(scene.Width, scene.Height), scene.Camera);
                scene.Engine.BeginFrame();
                var cmd = ctx.AcquireCommandBuffer();
                cmd.ResetQueryPool(pool, 0, 2);
                cmd.WriteTimestamp(pool, 0);
                cmd = scene.Engine.RenderOffscreen(scene.RenderContext, scene.World, scene.Target, cmd);
                cmd.WriteTimestamp(pool, 1);
                scene.Engine.Submit(cmd, TextureHandle.Null);
                ctx.WaitAll();
                var handle = GCHandle.Alloc(stamps, GCHandleType.Pinned);
                try
                {
                    if (ctx.GetQueryPoolResults(pool, 0, 2, sizeof(ulong) * 2, handle.AddrOfPinnedObject(), sizeof(ulong)))
                    {
                        times.Add((stamps[1] - stamps[0]) * periodMs);
                    }
                }
                finally
                {
                    handle.Free();
                }
            }
            Assert.IsTrue(times.Count > 0, $"No timestamps were read for '{name}'.");
            times.Sort();
            report.AppendLine($"  {name,-14} {times[times.Count / 2]:F3} ms");
        }
        Console.WriteLine(report);
    }
}
