using System.Runtime.InteropServices;
using HelixToolkit.Nex.Engine.Cameras;
using HelixToolkit.Nex.Engine.Components;
using HelixToolkit.Nex.Geometries;
using HelixToolkit.Nex.Graphics.Vulkan;
using HelixToolkit.Nex.Maths;
using HelixToolkit.Nex.Rendering;
using HelixToolkit.Nex.Rendering.Components;
using HelixToolkit.Nex.Repository;
using HelixToolkit.Nex.Scene;
using HelixToolkit.Nex.Shaders.Frag;
using HelixToolkit.Nex.Textures;
using TextureHandle = HelixToolkit.Nex.Handle<HelixToolkit.Nex.Graphics.Texture>;

namespace HelixToolkit.Nex.Engine.Tests;

/// <summary>
/// Renders a normal-mapped sphere on a real (headless) Vulkan device. Normal maps follow glTF: red
/// points to the right of the image and green to its top (+Y), so a surface whose map tilts towards
/// the light must get brighter than one whose map tilts away from it.
/// </summary>
[TestClass]
[TestCategory("GPURequired")]
[TestCategory("Integration")]
public class NormalMapRenderingTests
{
    private const int ImageSize = 128;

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

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public void NormalMapTiltedTowardsLight_IsBrighter(bool mirroredU, bool tiltGreen)
    {
        // The sphere's north pole (+Z) is the top of the image. Seen from -X, +Y is to the left and
        // the image's right (east, growing theta) is -Y; mirroring U swaps it.
        var tilt = tiltGreen ? new Vector2(0, 0.6f) : new Vector2(0.6f, 0);
        var towards = tiltGreen ? Vector3.UnitZ : mirroredU ? Vector3.UnitY : -Vector3.UnitY;
        var lightDirection = Vector3.Normalize(Vector3.UnitX - towards);

        var towardsLight = RenderCenterLuminance(tilt, mirroredU, lightDirection);
        var awayFromLight = RenderCenterLuminance(-tilt, mirroredU, lightDirection);

        Assert.IsTrue(
            towardsLight > awayFromLight * 1.5f,
            $"Tilted towards the light: {towardsLight}, away from it: {awayFromLight}."
        );
    }

    private static float RenderCenterLuminance(Vector2 tilt, bool mirroredU, Vector3 lightDirection)
    {
        var ctx = _context!;
        using var engine = EngineBuilder
            .Create(ctx)
            .WithDefaultNodes(false)
            .WithTransparent(TransparentMode.None)
            .RenderToCustomTarget(Format.RGBA_UN8)
            .Build();
        var renderContext = engine.CreateRenderContext();
        renderContext.Initialize();
        using var world = engine.CreateWorldDataProvider();
        world.Initialize();

        var normal = new Vector3(tilt, MathF.Sqrt(1 - tilt.LengthSquared()));
        using var image = Image.New2D(4, 4, 1, Format.RGBA_UN8);
        var texels = new byte[4 * 4 * 4];
        for (var i = 0; i < texels.Length; i += 4)
        {
            texels[i] = (byte)MathF.Round((normal.X * 0.5f + 0.5f) * 255);
            texels[i + 1] = (byte)MathF.Round((normal.Y * 0.5f + 0.5f) * 255);
            texels[i + 2] = (byte)MathF.Round((normal.Z * 0.5f + 0.5f) * 255);
            texels[i + 3] = 255;
        }
        Marshal.Copy(texels, 0, image.DataPointer, texels.Length);

        var material = engine.ResourceManager.PBRPropertyManager.Create(PBRShadingMode.PBR);
        material.Albedo = new Color4(0.5f, 0.5f, 0.5f, 1f);
        material.Roughness = 1f;
        material.Metallic = 0f;
        material.Ao = 1f;
        material.Opacity = 1f;
        material.NormalMap = engine.ResourceManager.TextureRepository.GetOrCreateFromImage("Normal", image, false);
        material.Sampler = engine.ResourceManager.SamplerRepository.GetOrCreate(
            SamplerStateDesc.LinearRepeat.DebugName,
            SamplerStateDesc.LinearRepeat
        );

        var builder = new MeshBuilder(true, true, true);
        builder.AddSphere(Vector3.Zero, 2, 64, 32);
        if (mirroredU)
        {
            for (var i = 0; i < builder.TextureCoordinates!.Count; i++)
            {
                var uv = builder.TextureCoordinates[i];
                builder.TextureCoordinates[i] = new Vector2(1 - uv.X, uv.Y);
            }
        }
        var geometry = builder.ToGeometry();
        engine.Add(geometry);

        var root = new Node(world.World, "Root");
        root.AddChild(
            new MeshNode(world.World, "Sphere") { Geometry = geometry, MaterialProperties = material }
        );
        var light = new Node(world.World, "Sun") { Transform = new Transform() };
        light.Entity.Set(
            new DirectionalLightInfo
            {
                Direction = lightDirection,
                Color = new Color4(1f, 1f, 1f, 1f),
                Intensity = 2f,
            }
        );
        root.AddChild(light);

        var camera = new PerspectiveCamera
        {
            Position = new Vector3(-8, 0, 0),
            Target = Vector3.Zero,
            Up = Vector3.UnitZ,
            FarPlane = 100,
        };
        using var target = ctx.CreateRenderTarget2D(Format.RGBA_UN8, ImageSize, ImageSize, debugName: "NormalMapTarget");
        for (var i = 0; i < 4; ++i)
        {
            renderContext.Update(new Size(ImageSize, ImageSize), camera);
            engine.BeginFrame();
            var cmd = engine.RenderOffscreen(renderContext, world, target);
            engine.Submit(cmd, TextureHandle.Null);
        }
        ctx.WaitAll();

        var pixels = new byte[ImageSize * ImageSize * 4];
        var handle = GCHandle.Alloc(pixels, GCHandleType.Pinned);
        try
        {
            var result = ctx.Download(
                target,
                new TextureRangeDesc { Dimensions = new Dimensions(ImageSize, ImageSize, 1) },
                handle.AddrOfPinnedObject(),
                (uint)pixels.Length
            );
            Assert.AreEqual(ResultCode.Ok, result, "Readback of the render target failed.");
        }
        finally
        {
            handle.Free();
            renderContext.Teardown();
        }

        var center = (ImageSize / 2 * ImageSize + ImageSize / 2) * 4;
        return 0.2126f * pixels[center] + 0.7152f * pixels[center + 1] + 0.0722f * pixels[center + 2];
    }
}
