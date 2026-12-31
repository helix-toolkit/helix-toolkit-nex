using HelixToolkit.Nex.ECS;
using HelixToolkit.Nex.Engine.Cameras;
using HelixToolkit.Nex.Geometries;
using HelixToolkit.Nex.Graphics.Vulkan;
using HelixToolkit.Nex.Maths;
using HelixToolkit.Nex.Rendering;
using HelixToolkit.Nex.Rendering.Components;
using HelixToolkit.Nex.Scene;
using TextureHandle = HelixToolkit.Nex.Handle<HelixToolkit.Nex.Graphics.Texture>;

namespace HelixToolkit.Nex.Engine.Tests;

[TestClass]
public sealed class LinePickPositionTests
{
    /// <summary>Two horizontal segments, at y = 0 and y = 1.</summary>
    private static Geometry CreateGeometry()
    {
        var geometry = new Geometry();
        geometry.Vertices.Add(new Vector4(-1, 0, 0, 1));
        geometry.Vertices.Add(new Vector4(1, 0, 0, 1));
        geometry.Vertices.Add(new Vector4(-1, 1, 0, 1));
        geometry.Vertices.Add(new Vector4(1, 1, 0, 1));
        return geometry;
    }

    private static void AssertNear(Vector3 expected, Vector3 actual, float tolerance = 1e-4f) =>
        Assert.IsTrue(Vector3.Distance(expected, actual) <= tolerance, $"{actual} instead of {expected}");

    [TestMethod]
    [DataRow(0u, 0.5f, 0.1f, 0.5f, 0f, DisplayName = "Next to the first segment")]
    [DataRow(1u, -0.5f, 0.9f, -0.5f, 1f, DisplayName = "Next to the second segment")]
    [DataRow(0u, 1.1f, 0f, 1f, 0f, DisplayName = "Beyond the end")]
    [DataRow(0u, -1.1f, 0f, -1f, 0f, DisplayName = "Beyond the start")]
    public void Pick_ReturnsNearestPointOfSegment(uint instanceId, float x, float y, float expectedX, float expectedY)
    {
        using var world = World.CreateWorld();
        var entity = world.CreateEntity();
        entity.Set(new LineDrawInfo { Geometry = CreateGeometry() });
        var ray = new Ray(new Vector3(x, y, 5), -Vector3.UnitZ);
        var expected = new Vector3(expectedX, expectedY, 0);

        Assert.IsTrue(entity.TryGetPickPosition(instanceId, 0, ray, out var position, out var type));
        Assert.AreEqual(PickedGeometryType.Line, type);
        AssertNear(expected, position);

        var offset = new Vector3(10, 20, 30);
        entity.Set(new WorldTransform(Matrix4x4.CreateScale(2) * Matrix4x4.CreateTranslation(offset)));
        ray = new Ray(ray.Position * 2 + offset, ray.Direction);

        Assert.IsTrue(entity.TryGetPickPosition(instanceId, 0, ray, out position, out _));
        AssertNear(expected * 2 + offset, position);
    }

    [TestMethod]
    [TestCategory("GPURequired")]
    [TestCategory("Integration")]
    public void RenderedLines_ArePickedAtTheirWorldPosition()
    {
        const int size = 96;
        var offset = new Vector3(0.5f, -1.5f, 0);
        using var context = VulkanBuilder.CreateHeadless(
            new VulkanContextConfig { TerminateOnValidationError = true }
        );
        using var engine = EngineBuilder
            .Create(context)
            .WithDefaultNodes(false)
            .RenderToCustomTarget(Format.RGBA_UN8)
            .Build();
        using var world = engine.CreateWorldDataProvider();
        Assert.IsTrue(world.Initialize());
        var viewport = engine.CreateRenderContext();
        viewport.Initialize();
        using var target = context.CreateRenderTarget2D(Format.RGBA_UN8, size, size, debugName: "Target");
        try
        {
            var geometry = CreateGeometry();
            engine.Add(geometry);
            var node = new LineNode(world.World, "Lines")
            {
                Geometry = geometry,
                Hitable = true,
                RenderSpace = RenderSpace.Screen,
                LineThickness = 6,
            };
            node.Transform = new Transform { Translation = offset };
            var camera = new PerspectiveCamera
            {
                Position = new Vector3(0, 0, 8),
                Target = Vector3.Zero,
                FarPlane = 100,
            };
            for (var i = 0; i < 3; ++i)
            {
                viewport.Update(new Size(size, size), camera);
                engine.BeginFrame();
                engine.Submit(engine.RenderOffscreen(viewport, world, target), TextureHandle.Null);
            }
            context.WaitAll();

            for (var i = 0; i < 2; ++i)
            {
                var expected = new Vector3(0.5f, i, 0) + offset;
                var clip = Vector4.Transform(new Vector4(expected, 1), viewport.CameraParams.ViewProjection);
                var x = (int)((clip.X / clip.W * 0.5f + 0.5f) * size);
                var y = (int)((0.5f - clip.Y / clip.W * 0.5f) * size);
                Assert.IsTrue(viewport.TryPick(x, y, out var hit), $"Segment {i}");
                Assert.AreEqual(node.Entity, hit.Entity);
                Assert.AreEqual((uint)i, hit.InstanceId);
                Assert.AreEqual(PickedGeometryType.Line, hit.PickGeometryType);
                Assert.AreEqual(expected.Y, hit.WorldPosition.Y, 1e-4f);
                Assert.AreEqual(expected.Z, hit.WorldPosition.Z, 1e-4f);
                Assert.AreEqual(expected.X, hit.WorldPosition.X, 0.15f); // One pixel
            }
        }
        finally
        {
            context.WaitAll();
            viewport.Teardown();
        }
    }
}
