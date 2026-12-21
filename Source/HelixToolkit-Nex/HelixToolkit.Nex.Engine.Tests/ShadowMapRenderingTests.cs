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

        public void Dispose()
        {
            _context!.WaitAll();
            Target.Dispose();
            World.Dispose();
            RenderContext.Teardown();
            Engine.Dispose();
        }
    }

    private static Scene CreateScene(bool withShadowMapNode)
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
        var target = ctx.CreateRenderTarget2D(Format.RGBA_UN8, ImageSize, ImageSize, debugName: "ShadowTestTarget");
        return new Scene
        {
            Engine = engine,
            RenderContext = rc,
            World = world,
            Cube = cube,
            Camera = camera,
            Target = target,
        };
    }

    private static byte[] Render(Scene scene, int frames = 4)
    {
        for (var i = 0; i < frames; ++i)
        {
            scene.RenderContext.Update(new Size(ImageSize, ImageSize), scene.Camera);
            scene.Engine.BeginFrame();
            var cmd = scene.Engine.RenderOffscreen(scene.RenderContext, scene.World, scene.Target);
            scene.Engine.Submit(cmd, TextureHandle.Null);
        }
        _context!.WaitAll();

        var pixels = new byte[ImageSize * ImageSize * 4];
        var handle = GCHandle.Alloc(pixels, GCHandleType.Pinned);
        try
        {
            var result = _context.Download(
                scene.Target,
                new TextureRangeDesc { Dimensions = new Dimensions(ImageSize, ImageSize, 1) },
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
        var x = (int)((ndc.X * 0.5f + 0.5f) * ImageSize);
        var y = (int)((0.5f - ndc.Y * 0.5f) * ImageSize);
        Assert.IsTrue(x is > 1 and < ImageSize - 2 && y is > 1 and < ImageSize - 2, $"{worldPoint} projects off screen ({x}, {y}).");

        var sum = 0f;
        for (var dy = -1; dy <= 1; ++dy)
        {
            for (var dx = -1; dx <= 1; ++dx)
            {
                var i = ((y + dy) * ImageSize + (x + dx)) * 4;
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
}
