using System.Runtime.InteropServices;
using HelixToolkit.Nex.ECS;
using HelixToolkit.Nex.Engine.Cameras;
using HelixToolkit.Nex.Engine.Components;
using HelixToolkit.Nex.Geometries;
using HelixToolkit.Nex.Graphics.Vulkan;
using HelixToolkit.Nex.Maths;
using HelixToolkit.Nex.Rendering;
using HelixToolkit.Nex.Rendering.Components;
using HelixToolkit.Nex.Rendering.PostEffects;
using HelixToolkit.Nex.Scene;
using HelixToolkit.Nex.Shaders;
using HelixToolkit.Nex.Shaders.Frag;
using TextureHandle = HelixToolkit.Nex.Handle<HelixToolkit.Nex.Graphics.Texture>;

namespace HelixToolkit.Nex.Engine.Tests;

/// <summary>
/// Cuts meshes on a real (headless) Vulkan device and checks where caps are drawn. There are no lights,
/// so only the caps have a color.
/// </summary>
[TestClass]
[TestCategory("GPURequired")]
[TestCategory("Integration")]
public sealed class CrossSectionTests
{
    private const int Size = 96;

    /// <summary>Keeps z &lt; 0, so the camera at +z looks at the cut.</summary>
    private static readonly Plane CutFront = new(-Vector3.UnitZ, 0);

    private static IContext? _context;
    private static Engine? _engine;

    [ClassInitialize]
    public static void ClassInit(TestContext context)
    {
        _context = VulkanBuilder.CreateHeadless(
            new VulkanContextConfig { TerminateOnValidationError = true }
        );
        _engine = EngineBuilder
            .Create(_context)
            .WithDefaultNodes(false)
            .WithShadowMap()
            .WithCrossSection()
            .WithPostEffects(static effects => effects.AddEffect(new WireframePostEffect()))
            .RenderToCustomTarget(Format.RGBA_UN8)
            .Build();
    }

    [ClassCleanup]
    public static void ClassCleanup()
    {
        _engine?.Dispose();
        _context?.Dispose();
    }

    private sealed class Scene : IDisposable
    {
        private readonly WorldDataProvider _world = _engine!.CreateWorldDataProvider();
        private readonly TextureResource _target;
        private readonly Node _root;

        public RenderContext Context { get; } = _engine!.CreateRenderContext();

        public Camera Camera { get; set; } =
            new PerspectiveCamera { Position = new Vector3(0, 0, 8), Target = Vector3.Zero, FarPlane = 100 };

        public Scene(params ReadOnlySpan<Plane> planes)
        {
            Context.Initialize();
            _world.Initialize();
            _root = new Node(_world.World, "Root");
            _target = _context!.CreateRenderTarget2D(Format.RGBA_UN8, Size, Size, debugName: "Target");
            Context.CrossSection.SetPlanes(planes);
        }

        public MeshNode Add(MeshBuilder builder, Vector3 albedo, MeshDrawInfo info = default)
        {
            var geometry = builder.ToGeometry();
            _engine!.Add(geometry);
            var material = _engine!.ResourceManager.PBRPropertyManager.Create(PBRShadingMode.PBR)!;
            material.Properties.Albedo = albedo;
            material.Properties.Opacity = 1;
            material.NotifyUpdated();
            var node = new MeshNode(_world.World, "Mesh");
            info.Geometry = geometry;
            info.MaterialProperties = material;
            info.Hitable = true;
            info.Cullable = true;
            node.Entity.Set(info);
            _root.AddChild(node);
            return node;
        }

        public void AddDirectionalLight()
        {
            var sun = new Node(_world.World, "Sun");
            sun.Entity.Set(
                new DirectionalLightInfo
                {
                    Direction = -Vector3.UnitY,
                    Color = new Color4(1f, 1f, 1f, 1f),
                    Intensity = 1,
                }
            );
            _root.AddChild(sun);
        }

        public T Add<T>(Func<World, T> create)
            where T : Node
        {
            var node = create(_world.World);
            _root.AddChild(node);
            return node;
        }

        public byte[] Render()
        {
            for (var i = 0; i < 3; ++i)
            {
                Context.Update(new Size(Size, Size), Camera);
                _engine!.BeginFrame();
                var commands = _engine.RenderOffscreen(Context, _world, _target);
                _engine.Submit(commands, TextureHandle.Null);
            }
            _context!.WaitAll();
            var pixels = new byte[Size * Size * 4];
            var handle = GCHandle.Alloc(pixels, GCHandleType.Pinned);
            try
            {
                _context
                    .Download(
                        _target,
                        new TextureRangeDesc { Dimensions = new Dimensions(Size, Size, 1) },
                        handle.AddrOfPinnedObject(),
                        (uint)pixels.Length
                    )
                    .CheckResult();
            }
            finally
            {
                handle.Free();
            }
            return pixels;
        }

        public (int X, int Y) Project(Vector3 point)
        {
            var clip = Vector4.Transform(new Vector4(point, 1), Context.CameraParams.ViewProjection);
            return (
                (int)((clip.X / clip.W * 0.5f + 0.5f) * Size),
                (int)((0.5f - clip.Y / clip.W * 0.5f) * Size)
            );
        }

        public (byte R, byte G, byte B) At(byte[] pixels, Vector3 point)
        {
            var (x, y) = Project(point);
            var i = (y * Size + x) * 4;
            return (pixels[i], pixels[i + 1], pixels[i + 2]);
        }

        public void Dispose()
        {
            _context!.WaitAll();
            _target.Dispose();
            _world.Dispose();
            Context.Teardown();
        }
    }

    private static readonly Vector3 Red = new(1, 0, 0);
    private static readonly Vector3 Green = new(0, 1, 0);

    private static bool IsRed((byte R, byte G, byte B) c) => c.R > 100 && c.G < 60 && c.B < 60;

    private static MeshBuilder Box(Vector3 center, float size, BoxFaces faces = BoxFaces.All)
    {
        var builder = new MeshBuilder(true, true, true);
        builder.AddBox(center, size, size, size, faces);
        return builder;
    }

    [TestMethod]
    public void Cap_FillsCutAndIsPickedOnPlane()
    {
        using var scene = new Scene(CutFront);
        var box = scene.Add(Box(Vector3.Zero, 2), Red);

        var pixels = scene.Render();

        Assert.IsTrue(IsRed(scene.At(pixels, Vector3.Zero)));
        Assert.IsTrue(IsRed(scene.At(pixels, new Vector3(0.9f, -0.9f, 0))));
        Assert.IsFalse(IsRed(scene.At(pixels, new Vector3(1.15f, 0, 0))));
        var (x, y) = scene.Project(new Vector3(0.5f, 0.25f, 0));
        Assert.IsTrue(scene.Context.TryPick(x, y, out var hit));
        Assert.AreEqual(PickedGeometryType.CrossSectionCap, hit.PickGeometryType);
        Assert.AreEqual(box.Entity, hit.Entity);
        Assert.IsTrue(
            Vector3.Distance(new Vector3(0.5f, 0.25f, 0), hit.WorldPosition) < 0.15f
                && MathF.Abs(hit.WorldPosition.Z) < 1e-3f,
            $"{hit.WorldPosition}"
        );
    }

    [TestMethod]
    public void Cap_IsOnlyDrawnWhenItIsVisibleAndEnabled()
    {
        using var scene = new Scene(new Plane(Vector3.UnitZ, 0)); // The camera is on the kept side
        scene.Add(Box(Vector3.Zero, 2), Red);
        Assert.IsFalse(IsRed(scene.At(scene.Render(), Vector3.Zero)));

        scene.Context.CrossSection.SetPlanes(CutFront);
        Assert.IsTrue(IsRed(scene.At(scene.Render(), Vector3.Zero)));

        scene.Context.CrossSection.ShowCaps = false;
        Assert.IsFalse(IsRed(scene.At(scene.Render(), Vector3.Zero)));

        scene.Context.CrossSection.ShowCaps = true;
        scene.Context.CrossSection.SetPlanes(new Plane(-Vector3.UnitZ, -3)); // Cuts everything away
        scene.Render();
        var (x, y) = scene.Project(Vector3.Zero);
        Assert.IsFalse(scene.Context.TryPick(x, y, out _));
    }

    [TestMethod]
    public void MeshFlags_DisableClippingAndCap()
    {
        using var scene = new Scene(CutFront);
        scene.Add(Box(new Vector3(-1.5f, 0, 0), 2), Red, new MeshDrawInfo { Clippable = false });
        scene.Add(Box(new Vector3(1.5f, 0, 0), 2), Red, new MeshDrawInfo { HasCrossSectionCap = false });

        var pixels = scene.Render();

        Assert.IsFalse(IsRed(scene.At(pixels, new Vector3(-1.5f, 0, 0))));
        Assert.IsFalse(IsRed(scene.At(pixels, new Vector3(1.5f, 0, 0))));
        // The unclipped front face is still there. Behind the cut is the back of the other box.
        AssertPickedDepth(scene, new Vector3(-1.5f, 0, 1), 1);
        AssertPickedDepth(scene, new Vector3(1.5f, 0, -1), -1);

        static void AssertPickedDepth(Scene scene, Vector3 point, float z)
        {
            var (x, y) = scene.Project(point);
            Assert.IsTrue(scene.Context.TryPick(x, y, out var hit), $"{point}");
            Assert.AreEqual(PickedGeometryType.Mesh, hit.PickGeometryType);
            Assert.AreEqual(z, hit.WorldPosition.Z, 0.01f);
        }
    }

    [TestMethod]
    public void Cavity_IsNotFilled()
    {
        var builder = Box(Vector3.Zero, 3);
        var outer = builder.TriangleIndices.Count;
        builder.AddBox(Vector3.Zero, 1, 1, 1);
        for (var i = outer; i < builder.TriangleIndices.Count; i += 3)
        {
            (builder.TriangleIndices[i], builder.TriangleIndices[i + 1]) = (
                builder.TriangleIndices[i + 1],
                builder.TriangleIndices[i]
            );
        }
        using var scene = new Scene(CutFront);
        scene.Add(builder, Red);

        var pixels = scene.Render();

        Assert.IsTrue(IsRed(scene.At(pixels, new Vector3(1, 0, 0))));
        Assert.IsFalse(IsRed(scene.At(pixels, Vector3.Zero)));
    }

    [TestMethod]
    public void SecondPlane_TrimsCap()
    {
        using var scene = new Scene(CutFront, new Plane(Vector3.UnitX, 0)); // Keeps x > 0
        scene.Add(Box(Vector3.Zero, 2), Red);
        scene.Add(Box(new Vector3(0, 2.2f, 0), 2), Red);

        var pixels = scene.Render();

        foreach (var y in (float[])[0, 2.2f])
        {
            Assert.IsTrue(IsRed(scene.At(pixels, new Vector3(0.5f, y, 0))));
            Assert.IsFalse(IsRed(scene.At(pixels, new Vector3(-0.5f, y, 0))));
        }
    }

    [TestMethod]
    public void OpenMesh_DoesNotAffectCapsOfOtherMeshes()
    {
        using var scene = new Scene(CutFront);
        // Only the back face remains, so the count never returns to 0
        scene.Add(Box(Vector3.Zero, 4, BoxFaces.All & ~(BoxFaces.Front | BoxFaces.Back | BoxFaces.Left | BoxFaces.Right | BoxFaces.Top)), Green);
        scene.Add(Box(Vector3.Zero, 1), Red);

        var pixels = scene.Render();

        var red = 0;
        for (var i = 0; i < pixels.Length; i += 4)
        {
            red += IsRed((pixels[i], pixels[i + 1], pixels[i + 2])) ? 1 : 0;
        }
        var (left, bottom) = scene.Project(new Vector3(-0.5f, -0.5f, 0));
        var (right, top) = scene.Project(new Vector3(0.5f, 0.5f, 0));
        var expected = (right - left) * (bottom - top);
        Assert.IsTrue(red > expected * 0.8f && red < expected * 1.25f, $"{red} instead of {expected}");
    }

    [TestMethod]
    public void Cap_WorksWithOrthographicCameraAndTransform()
    {
        using var scene = new Scene(new Plane(new Vector3(0, -1, 0), 0));
        scene.Camera = new OrthographicCamera
        {
            Position = new Vector3(0, 10, 0),
            Target = Vector3.Zero,
            Up = Vector3.UnitZ,
            Width = 10,
            FarPlane = 100,
        };
        var node = scene.Add(Box(Vector3.Zero, 1), Red);
        node.Transform = new Transform { Translation = new Vector3(2, 0, 1), Scale = new Vector3(2, 1, 1) };

        var pixels = scene.Render();

        Assert.IsTrue(IsRed(scene.At(pixels, new Vector3(2.8f, 0, 1))));
        Assert.IsFalse(IsRed(scene.At(pixels, new Vector3(0, 0, 1))));
    }

    [TestMethod]
    public void Instances_AreCapped()
    {
        var instancing = new Instancing(false);
        instancing.Transforms.Add(Instance(-2));
        instancing.Transforms.Add(Instance(2));
        Assert.IsTrue(_engine!.ResourceManager.InstancingManager.Add(instancing));
        using var scene = new Scene(CutFront);
        scene.Add(Box(Vector3.Zero, 1), Red, new MeshDrawInfo { Instancing = instancing });

        var pixels = scene.Render();

        Assert.IsTrue(IsRed(scene.At(pixels, new Vector3(-2, 0, 0))));
        Assert.IsTrue(IsRed(scene.At(pixels, new Vector3(2, 0, 0))));
        Assert.IsFalse(IsRed(scene.At(pixels, Vector3.Zero)));

        static InstanceTransform Instance(float x) =>
            Instancing.Identity with
            {
                Translation = new Vector3(x, 0, 0),
            };
    }

    [TestMethod]
    public void HatchingShadowsAndWireframe_Work()
    {
        using var scene = new Scene(CutFront);
        scene.AddDirectionalLight();
        var box = scene.Add(Box(Vector3.Zero, 4), Red);
        box.Entity.Set(new WireframePostEffect.WireframeOverlay { Color = new Color4(0, 0, 1, 1) });
        var config = scene.Context.CrossSection;
        config.ClipShadows = true;
        config.CapColor = new Color4(1, 0, 0, 1);
        config.HatchColor = new Color4(0, 1, 0, 1);
        config.HatchSpacing = 8;
        config.HatchWidth = 3;

        var pixels = scene.Render();

        int red = 0,
            green = 0;
        for (var i = 0; i < pixels.Length; i += 4)
        {
            red += pixels[i] > 100 && pixels[i + 1] < 60 ? 1 : 0;
            green += pixels[i + 1] > 100 && pixels[i] < 60 ? 1 : 0;
        }
        Assert.IsTrue(red > green && green > red / 5, $"Red {red}, green {green}");
    }

    [TestMethod]
    [DataRow("Line")]
    [DataRow("Point")]
    [DataRow("Billboard")]
    public void LinesPointsAndBillboards_AreClipped(string type)
    {
        using var scene = new Scene();
        var left = new Vector3(-0.5f, 0, 0);
        var right = new Vector3(0.5f, 0, 0);
        if (type == "Billboard")
        {
            var billboard = new BillboardGeometry();
            billboard.Add(Vector3.Zero, 4, 4);
            scene.Add(world => new HelixToolkit.Nex.Engine.Scene.BillboardNode(world, type)).Entity.Set(
                new BillboardDrawInfo
                {
                    BillboardGeometry = billboard,
                    Anchor = BillboardAnchor.Center,
                    BillboardMaterialName = "Default",
                }
            );
        }
        else
        {
            var geometry = new Geometry();
            geometry.Vertices.Add(new Vector4(type == "Line" ? -2 : 0, 0, 0, 1));
            geometry.VertexColors.Add(Vector4.One);
            if (type == "Line")
            {
                geometry.Vertices.Add(new Vector4(2, 0, 0, 1));
                geometry.VertexColors.Add(Vector4.One);
            }
            _engine!.Add(geometry);
            if (type == "Line")
            {
                var node = scene.Add(world => new LineNode(world, type));
                node.Geometry = geometry;
                node.LineThickness = 8;
            }
            else
            {
                var node = scene.Add(world => new PointCloudNode(world, type));
                node.Geometry = geometry;
                node.Entity.Get<PointDrawInfo>().PointSize = 4;
            }
        }

        var pixels = scene.Render();
        var background = scene.At(pixels, new Vector3(0, 3, 0));
        Assert.AreNotEqual(background, scene.At(pixels, left));
        Assert.AreNotEqual(background, scene.At(pixels, right));

        scene.Context.CrossSection.SetPlanes(new Plane(Vector3.UnitX, 0));
        pixels = scene.Render();
        if (type == "Line") // Billboards are clipped as a whole at their anchor
        {
            Assert.AreEqual(background, scene.At(pixels, left));
            Assert.AreNotEqual(background, scene.At(pixels, right));
        }

        scene.Context.CrossSection.SetPlanes(new Plane(Vector3.UnitX, -3));
        pixels = scene.Render();
        Assert.AreEqual(background, scene.At(pixels, left));
        Assert.AreEqual(background, scene.At(pixels, right));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void PickingCapOfPreviousPlanes_ReturnsNoHit(bool disable)
    {
        using var scene = new Scene(CutFront);
        scene.Add(Box(Vector3.Zero, 2), Red);
        scene.Render();
        var (x, y) = scene.Project(new Vector3(0.5f, 0.25f, 0));

        if (disable)
        {
            scene.Context.CrossSection.Enabled = false;
        }
        else
        {
            scene.Context.CrossSection.ClearPlanes();
        }

        Assert.IsFalse(scene.Context.TryPick(x, y, out _));
    }

    [TestMethod]
    [DataRow(100f)]
    [DataRow(12f)] // Cuts off the back of the box
    public void Cap_DoesNotDependOnFarPlane(float farPlane)
    {
        using var scene = new Scene(CutFront);
        scene.Camera = new PerspectiveCamera
        {
            Position = new Vector3(0, 3, 8),
            Target = Vector3.Zero,
            FarPlane = farPlane,
        };
        var builder = new MeshBuilder(true, true, true);
        builder.AddBox(new Vector3(0, -2, 0), 4, 4, 60);
        scene.Add(builder, Red);

        var pixels = scene.Render();

        Assert.IsTrue(IsRed(scene.At(pixels, new Vector3(0, -1, 0))));
        Assert.IsFalse(IsRed(scene.At(pixels, new Vector3(0, 0.6f, 0))));
    }

    [TestMethod]
    public void InstancedCap_WorksWithInfiniteFarPlane()
    {
        var instancing = new Instancing(false);
        instancing.Transforms.Add(Instancing.Identity);
        Assert.IsTrue(_engine!.ResourceManager.InstancingManager.Add(instancing));
        using var scene = new Scene(CutFront);
        scene.Camera = new PerspectiveCamera
        {
            Position = new Vector3(0, 0, 8),
            Target = Vector3.Zero,
            FarPlane = float.PositiveInfinity,
        };
        scene.Add(Box(Vector3.Zero, 2), Red, new MeshDrawInfo { Instancing = instancing });

        var pixels = scene.Render();

        Assert.IsTrue(IsRed(scene.At(pixels, Vector3.Zero)));
        Assert.IsTrue(IsRed(scene.At(pixels, new Vector3(0.9f, -0.9f, 0))));
        Assert.IsFalse(IsRed(scene.At(pixels, new Vector3(1.15f, 0, 0))));
    }

    [TestMethod]
    public void MirroredMesh_IsCapped()
    {
        using var scene = new Scene(CutFront);
        var node = scene.Add(Box(Vector3.Zero, 2), Red);
        node.Transform = new Transform { Scale = new Vector3(-1, 1, 1) };

        Assert.IsTrue(IsRed(scene.At(scene.Render(), Vector3.Zero)));
    }
}
