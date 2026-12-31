using HelixToolkit.Nex.ECS;
using HelixToolkit.Nex.Engine.Cameras;
using HelixToolkit.Nex.Geometries;
using HelixToolkit.Nex.Graphics.Vulkan;
using HelixToolkit.Nex.Maths;
using HelixToolkit.Nex.Rendering.Components;
using HelixToolkit.Nex.Scene;
using HelixToolkit.Nex.Shaders;
using TextureHandle = HelixToolkit.Nex.Handle<HelixToolkit.Nex.Graphics.Texture>;

namespace HelixToolkit.Nex.Engine.Tests;

/// <summary>
/// Each point is drawn as an instance of a quad, so the picked instance id is the index of the point and
/// the primitive id is only the triangle of the quad.
/// </summary>
[TestClass]
public sealed class PointPickPositionTests
{
    private static readonly Vector3[] Points = [new(-2, 0, 0), new(0, 0, 0), new(2, 1, 0)];

    private static Geometry CreateGeometry()
    {
        var geometry = new Geometry();
        foreach (var point in Points)
        {
            geometry.Vertices.Add(new Vector4(point, 1));
        }
        return geometry;
    }

    [TestMethod]
    [DataRow(0u, 1u)]
    [DataRow(1u, 0u)]
    [DataRow(2u, 0u)]
    public void Pick_ReturnsWorldPositionOfInstance(uint instanceId, uint primitiveId)
    {
        using var world = World.CreateWorld();
        var entity = world.CreateEntity();
        entity.Set(new PointDrawInfo(CreateGeometry()));

        Assert.IsTrue(entity.TryGetPickPosition(instanceId, primitiveId, default, out var position, out var type));
        Assert.AreEqual(PickedGeometryType.Point, type);
        Assert.AreEqual(Points[instanceId], position);

        var transform = Matrix4x4.CreateScale(2) * Matrix4x4.CreateTranslation(10, 20, 30);
        entity.Set(new WorldTransform(transform));

        Assert.IsTrue(entity.TryGetPickPosition(instanceId, primitiveId, default, out position, out _));
        Assert.AreEqual(Points[instanceId] * 2 + new Vector3(10, 20, 30), position);
    }

    [TestMethod]
    public void UnknownPoint_IsNotPicked()
    {
        using var world = World.CreateWorld();
        var entity = world.CreateEntity();
        entity.Set(new PointDrawInfo(CreateGeometry()));

        Assert.IsFalse(entity.TryGetPickPosition((uint)Points.Length, 0, default, out _, out var type));
        Assert.AreEqual(PickedGeometryType.None, type);
    }

    [TestMethod]
    [TestCategory("GPURequired")]
    [TestCategory("Integration")]
    public void RenderedPoints_ArePickedAtTheirWorldPosition()
    {
        const int size = 96;
        var offset = new Vector3(0.5f, -1, 0);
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
            var node = new PointCloudNode(world.World, "Points") { Geometry = geometry, Hitable = true };
            node.Entity.Get<PointDrawInfo>().PointSize = 0.8f;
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

            for (var i = 0; i < Points.Length; ++i)
            {
                var expected = Points[i] + offset;
                var clip = Vector4.Transform(new Vector4(expected, 1), viewport.CameraParams.ViewProjection);
                var x = (int)((clip.X / clip.W * 0.5f + 0.5f) * size);
                var y = (int)((0.5f - clip.Y / clip.W * 0.5f) * size);
                Assert.IsTrue(viewport.TryPick(x, y, out var hit), $"Point {i}");
                Assert.AreEqual(node.Entity, hit.Entity);
                Assert.AreEqual((uint)i, hit.InstanceId);
                Assert.IsTrue(Vector3.Distance(expected, hit.WorldPosition) < 1e-4f, $"{hit.WorldPosition}");
            }
        }
        finally
        {
            context.WaitAll();
            viewport.Teardown();
        }
    }
}
