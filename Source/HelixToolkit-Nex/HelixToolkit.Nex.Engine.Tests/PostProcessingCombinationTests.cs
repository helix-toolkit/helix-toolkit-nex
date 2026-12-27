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
/// Post-processing nodes share ping-pong targets, so every combination of the optional nodes must
/// build a valid render graph and still present the scene.
/// </summary>
[TestClass]
[TestCategory("GPURequired")]
[TestCategory("Integration")]
public class PostProcessingCombinationTests
{
    private const int ImageSize = 64;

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

    public static IEnumerable<object[]> Combinations =>
        from antiAliasing in new[] { "None", "FXAA", "SMAA" }
        from bloom in new[] { false, true }
        from ssaoAndFps in new[] { false, true }
        select new object[] { antiAliasing, bloom, ssaoAndFps };

    [TestMethod]
    [DynamicData(nameof(Combinations))]
    public unsafe void Combination_RendersTheScene(string antiAliasing, bool bloom, bool ssaoAndFps)
    {
        var ctx = _context!;
        var builder = EngineBuilder
            .Create(ctx)
            .WithDefaultNodes(false)
            .RenderToCustomTarget(Format.RGBA_UN8);
        if (antiAliasing == "FXAA")
        {
            builder.WithFXAA();
        }
        else if (antiAliasing == "SMAA")
        {
            builder.WithSMAA();
        }
        if (bloom)
        {
            builder.WithBloom();
        }
        if (ssaoAndFps)
        {
            builder.WithSSAO().WithFPS();
        }

        using var engine = builder.Build();
        var renderContext = engine.CreateRenderContext();
        renderContext.Initialize();
        using var world = engine.CreateWorldDataProvider();
        world.Initialize();

        var material = engine.ResourceManager.PBRPropertyManager.Create(PBRShadingMode.Unlit);
        material.Properties.Albedo = new Vector3(0f, 0.8f, 0f);
        material.Properties.Opacity = 1f;
        material.NotifyUpdated();
        var meshBuilder = new MeshBuilder(true, true, true);
        meshBuilder.AddBox(Vector3.Zero, 2, 2, 2);
        var geometry = meshBuilder.ToMesh().ToGeometry();
        engine.Add(geometry);
        var cube = new MeshNode(world.World, "Cube");
        cube.Entity.Set(new MeshDrawInfo(geometry, material));

        var camera = new PerspectiveCamera { Position = new Vector3(0, 0, 5), Target = Vector3.Zero };
        using var target = ctx.CreateRenderTarget2D(Format.RGBA_UN8, ImageSize, ImageSize, debugName: "Target");
        for (var i = 0; i < 4; ++i)
        {
            renderContext.Update(new Size(ImageSize, ImageSize), camera);
            engine.BeginFrame();
            var cmd = engine.RenderOffscreen(renderContext, world, target);
            engine.Submit(cmd, TextureHandle.Null);
        }
        ctx.WaitAll();

        var pixels = new byte[ImageSize * ImageSize * 4];
        fixed (byte* p = pixels)
        {
            Assert.AreEqual(
                ResultCode.Ok,
                ctx.Download(
                    target,
                    new TextureRangeDesc { Dimensions = new Dimensions(ImageSize, ImageSize, 1) },
                    (nint)p,
                    (uint)pixels.Length
                )
            );
        }
        renderContext.Teardown();

        var center = ((ImageSize / 2 * ImageSize) + (ImageSize / 2)) * 4;
        Assert.IsTrue(
            pixels[center + 1] > 60 && pixels[center + 1] > pixels[center] + 30,
            $"The green cube is missing: ({pixels[center]}, {pixels[center + 1]}, {pixels[center + 2]})."
        );
    }
}
