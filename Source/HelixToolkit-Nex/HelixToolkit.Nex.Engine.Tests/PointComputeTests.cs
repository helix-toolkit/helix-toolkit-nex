using System.Runtime.InteropServices;
using HelixToolkit.Nex.ECS;
using HelixToolkit.Nex.Engine.Cameras;
using HelixToolkit.Nex.Geometries;
using HelixToolkit.Nex.Graphics.Vulkan;
using HelixToolkit.Nex.Material;
using HelixToolkit.Nex.Maths;
using HelixToolkit.Nex.Rendering;
using HelixToolkit.Nex.Rendering.Components;
using HelixToolkit.Nex.Rendering.ComputeNodes;
using HelixToolkit.Nex.Scene;
using HelixToolkit.Nex.Shaders;
using Microsoft.Extensions.DependencyInjection;
using ComputePipelineHandle = HelixToolkit.Nex.Handle<HelixToolkit.Nex.Graphics.ComputePipeline>;
using TextureHandle = HelixToolkit.Nex.Handle<HelixToolkit.Nex.Graphics.Texture>;

namespace HelixToolkit.Nex.Engine.Tests;

/// <summary>
/// Custom compute shaders that move and recolor the points of point clouds.
/// </summary>
[TestClass]
public sealed class PointComputeTests
{
    private static readonly PointComputeShader Shader = new("Test", "position.x += getParameter(0).x;");

    private static Geometry CreateGeometry(int count = 3)
    {
        var geometry = new Geometry(isDynamic: true);
        for (var i = 0; i < count; ++i)
        {
            geometry.Vertices.Add(new Vector4(i, 0, 0, 1));
        }
        return geometry;
    }

    /// <summary>Fails for all shaders while <see cref="Broken"/> is set.</summary>
    private sealed class SwitchableManager(IContext context) : IPointComputeManager
    {
        private readonly PointComputeManager _manager = new(context);

        public bool Broken { get; set; }
        public int Count => _manager.Count;

        public ComputePipelineHandle GetPipeline(PointComputeShader shader) =>
            Broken ? ComputePipelineHandle.Null : _manager.GetPipeline(shader);

        public bool Remove(PointComputeShader shader) => _manager.Remove(shader);

        public void Clear() => _manager.Clear();

        public void Dispose() => _manager.Dispose();
    }

    /// <summary>A world on the mock backend, updated once per viewport like the engine does.</summary>
    private sealed class Scene : IDisposable
    {
        private readonly ServiceProvider _services;

        public MockContext Context { get; } = new();

        public WorldDataProvider Provider { get; }
        public World World => Provider.World;
        public SwitchableManager Manager { get; }
        public ReadOnlySpan<PointComputeDispatch> Dispatches => Provider.PointComputeData!.Dispatches;

        public Scene()
        {
            Context.Initialize();
            Manager = new SwitchableManager(Context);
            _services = new ServiceCollection()
                .AddSingleton<IContext>(Context)
                .AddSingleton<IPointComputeManager>(Manager)
                .AddSingleton<IResourceManager, ResourceManager>()
                .BuildServiceProvider();
            Provider = new WorldDataProvider(_services);
            Assert.AreEqual(ResultCode.Ok, Provider.ResourceManager.Initialize());
            Assert.IsTrue(Provider.Initialize());
            Provider.PointComputeData!.IsNodeEnabled = true;
        }

        public Geometry AddGeometry(int count = 3)
        {
            var geometry = CreateGeometry(count);
            Assert.IsTrue(Provider.ResourceManager.Geometries.Add(geometry).Valid);
            return geometry;
        }

        public PointCloudNode AddCloud(Geometry geometry, PointCompute? compute) =>
            new(World, "Points") { Geometry = geometry, Compute = compute };

        /// <summary>Updates the world for a viewport, and records and submits the work.</summary>
        /// <returns>The number of compute shaders to run.</returns>
        public int Update(ulong frame, bool submit = true)
        {
            Assert.IsTrue(Provider.Update(new FrameInfo(frame, TimeSpan.FromSeconds(frame))));
            var count = Dispatches.Length;
            var commands = Context.AcquireCommandBuffer();
            foreach (ref readonly var dispatch in Dispatches)
            {
                dispatch.Compute.MarkRecorded(in dispatch);
            }
            if (submit)
            {
                Context.Submit(commands, TextureHandle.Null, default);
            }
            else
            {
                Context.Discard(commands);
                Provider.PointComputeData!.OnCommandsDiscarded();
            }
            return count;
        }

        /// <summary>Gets the draw command that the last update has uploaded.</summary>
        public PointDraw GetDraw(PointCloudNode node)
        {
            foreach (var stream in Provider.PointDrawStreams.AllStreams)
            {
                var (draw, slot) = stream.GetDraw(node.Entity);
                if (slot >= 0)
                {
                    return draw;
                }
            }
            Assert.Fail("The point cloud is not drawn.");
            return default;
        }

        public void Dispose()
        {
            Provider.Dispose();
            _services.Dispose();
            Context.Dispose();
        }
    }

    [TestMethod]
    public void Cloud_DrawsTheOutputOfItsShader()
    {
        using var scene = new Scene();
        using var compute = new PointCompute(Shader) { Parameter0 = new Vector4(5) };
        var geometry = scene.AddGeometry();
        var node = scene.AddCloud(geometry, compute);

        Assert.AreEqual(1, scene.Update(1));

        Assert.IsTrue(compute.HasOutput(geometry));
        var constants = scene.Dispatches[0].Constants;
        Assert.AreEqual(3u, constants.PointCount);
        Assert.AreEqual(new Vector4(5), constants.Parameter0);
        Assert.AreEqual(1f, constants.Time);
        Assert.AreEqual(0ul, constants.SrcColorAddress);
        Assert.AreEqual(geometry.VertexBuffer.GpuAddress, constants.SrcVertexAddress);
        var draw = scene.GetDraw(node);
        Assert.AreNotEqual(0ul, draw.ComputedVertexBufferAddress);
        Assert.AreEqual(constants.DstVertexAddress, draw.ComputedVertexBufferAddress);
        Assert.AreEqual(constants.DstColorAddress, draw.ComputedColorBufferAddress);
        Assert.AreEqual(0u, draw.Cullable, "The bounds of the computed points are unknown.");

        node.Compute = null;
        Assert.AreEqual(0, scene.Update(2));
        Assert.AreEqual(0ul, scene.GetDraw(node).ComputedVertexBufferAddress);
        Assert.AreEqual(1u, scene.GetDraw(node).Cullable);
    }

    [TestMethod]
    public void Viewports_ShareTheResultOfAFrame()
    {
        using var scene = new Scene();
        using var compute = new PointCompute(Shader);
        scene.AddCloud(scene.AddGeometry(), compute);

        Assert.AreEqual(1, scene.Update(1));
        Assert.AreEqual(0, scene.Update(1));
        Assert.AreEqual(1, scene.Update(2));
        Assert.AreEqual(0, scene.Update(2));
        compute.Parameter1 = Vector4.One;
        Assert.AreEqual(1, scene.Update(2), "Changed between the viewports.");
        Assert.AreEqual(0, scene.Update(2));
        Assert.AreEqual(1, scene.Update(3));
    }

    [TestMethod]
    public void SharedCompute_RunsOnce_ForOneGeometry()
    {
        using var scene = new Scene();
        using var compute = new PointCompute(Shader);
        var geometry = scene.AddGeometry();
        var a = scene.AddCloud(geometry, compute);
        var b = scene.AddCloud(geometry, compute);
        var other = scene.AddCloud(scene.AddGeometry(), compute);

        Assert.AreEqual(1, scene.Update(1));

        var computed = new[] { a, b, other }.Count(n => scene.GetDraw(n).ComputedVertexBufferAddress != 0);
        // The entities have no defined order, so either geometry can be first
        Assert.AreEqual(compute.HasOutput(geometry) ? 2 : 1, computed);
    }

    [TestMethod]
    public void NewPointCount_ReplacesTheBuffers()
    {
        using var scene = new Scene();
        using var compute = new PointCompute(Shader);
        var geometry = scene.AddGeometry();
        var node = scene.AddCloud(geometry, compute);
        scene.Update(1);
        var before = scene.GetDraw(node).ComputedVertexBufferAddress;

        geometry.Vertices.Add(Vector4.UnitW);
        geometry.MarkDirty(GeometryBufferType.Vertex);
        for (ulong frame = 2; frame < 5; ++frame)
        {
            scene.Update(frame);
        }

        Assert.IsTrue(compute.HasOutput(geometry));
        Assert.AreEqual(4u, scene.Dispatches[0].Constants.PointCount);
        Assert.AreNotEqual(before, scene.GetDraw(node).ComputedVertexBufferAddress);
        Assert.AreEqual(compute.VertexBuffer.GpuAddress, scene.GetDraw(node).ComputedVertexBufferAddress);
    }

    [TestMethod]
    public void OriginalPoints_AreDrawn_WhileTheShaderCannotRun()
    {
        using var scene = new Scene();
        using var compute = new PointCompute(Shader);
        var node = scene.AddCloud(scene.AddGeometry(), compute);

        scene.Manager.Broken = true;
        Assert.AreEqual(0, scene.Update(1));
        Assert.AreEqual(0ul, scene.GetDraw(node).ComputedVertexBufferAddress);

        scene.Manager.Broken = false;
        Assert.AreEqual(1, scene.Update(2));
        Assert.AreNotEqual(0ul, scene.GetDraw(node).ComputedVertexBufferAddress);

        compute.Dispose();
        Assert.AreEqual(0, scene.Update(3));
        Assert.AreEqual(0ul, scene.GetDraw(node).ComputedVertexBufferAddress);
    }

    [TestMethod]
    public void DiscardedWork_IsRepeatedByTheNextViewport()
    {
        using var scene = new Scene();
        using var compute = new PointCompute(Shader);
        scene.AddCloud(scene.AddGeometry(), compute);
        for (ulong frame = 1; frame < 4; ++frame)
        {
            Assert.AreEqual(1, scene.Update(frame, submit: false));
            Assert.AreEqual(1, scene.Update(frame), "The first viewport has failed.");
            Assert.AreEqual(0, scene.Update(frame));
        }
    }

    /// <summary>Fails after the point compute node, before its commands are submitted.</summary>
    private sealed class FailingNode : ComputeNode
    {
        public override string Name => nameof(FailingNode);
        public override Color4 DebugColor => default;

        protected override bool OnSetup() => true;

        protected override bool CanRender(in RenderResources res) => true;

        protected override void OnSetupRender(in RenderResources res) { }

        protected override void OnRender(in RenderResources res) =>
            throw new InvalidOperationException("Simulated failure.");

        public override void AddToGraph(RenderGraph graph) =>
            graph.AddPass(
                RenderStage.Prepare,
                Name,
                inputs: [new(SystemBufferNames.BufferComputedPoints, ResourceType.Buffer)],
                outputs: []
            );
    }

    [TestMethod]
    public void FailedViewport_IsNotSkipped_AfterAnotherWorldWasSubmitted()
    {
        using var context = new MockContext();
        context.Initialize();
        using var engine = EngineBuilder
            .Create(context)
            .WithDefaultNodes(false)
            .RenderToCustomTarget(Format.RGBA_UN8)
            .Build();
        var failing = new FailingNode();
        Assert.IsTrue(engine.AddNode(failing));
        using var world = engine.CreateWorldDataProvider();
        using var other = engine.CreateWorldDataProvider();
        Assert.IsTrue(world.Initialize());
        Assert.IsTrue(other.Initialize());
        using var viewport = engine.CreateRenderContext();
        viewport.Initialize();
        viewport.WindowSize = new Size(32, 32);
        using var compute = new PointCompute(Shader);
        var geometry = CreateGeometry();
        engine.Add(geometry);
        _ = new PointCloudNode(world.World, "Points") { Geometry = geometry, Compute = compute };
        var time = TimeSpan.FromSeconds(1); // All viewports belong to one frame

        engine.BeginFrame(time);
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            engine.RenderOffscreen(viewport, world, TextureHandle.Null)
        );
        Assert.AreEqual(1, world.PointComputeData!.Dispatches.Length);
        failing.Enabled = false;
        Render(other);
        Render(world);
        Assert.AreEqual(1, world.PointComputeData.Dispatches.Length, "The first viewport has failed.");
        Render(world);
        Assert.AreEqual(0, world.PointComputeData.Dispatches.Length);

        void Render(WorldDataProvider provider)
        {
            engine.BeginFrame(time);
            engine.Submit(engine.RenderOffscreen(viewport, provider, TextureHandle.Null), TextureHandle.Null);
        }
    }

    [TestMethod]
    public void AlternatingGeometries_AreReported()
    {
        using var context = new MockContext();
        context.Initialize();
        using var compute = new PointCompute(Shader);
        var a = CreateGeometry();
        var b = CreateGeometry();
        Assert.AreEqual(ResultCode.Ok, a.UpdateBuffers(context));
        Assert.AreEqual(ResultCode.Ok, b.UpdateBuffers(context));

        Prepare(a, 1);
        Prepare(b, 1);
        Assert.IsFalse(compute.HasConflict, "The geometry was replaced once.");
        Prepare(a, 10);
        Assert.IsFalse(compute.HasConflict, "The geometry was replaced again much later.");
        Prepare(b, 10);
        Assert.IsTrue(compute.HasConflict);

        void Prepare(Geometry geometry, ulong frame) =>
            Assert.IsTrue(
                compute.TryPrepare(context, geometry, default, new FrameInfo(frame, default), 0, out _)
            );
    }

    [TestMethod]
    [DataRow(1, DisplayName = "Positions")]
    [DataRow(2, DisplayName = "Colors")]
    public void OriginalPoints_AreDrawn_IfABufferCannotBeCreated(int failing)
    {
        const int count = 7;
        using var scene = new Scene();
        using var compute = new PointCompute(Shader);
        var geometry = scene.AddGeometry(count);
        var node = scene.AddCloud(geometry, null);
        scene.Update(1);

        var attempts = 0;
        scene.Context.FailBufferCreation = desc =>
            desc.Storage == StorageType.Device
            && desc.DataSize == (uint)(count * Marshal.SizeOf<Vector4>())
            && ++attempts == failing;
        node.Compute = compute;
        Assert.AreEqual(0, scene.Update(2));
        Assert.AreEqual(0ul, scene.GetDraw(node).ComputedVertexBufferAddress);
        Assert.AreEqual(0, scene.Update(3));
        Assert.AreEqual(2, attempts, "It must not try again in every frame.");

        geometry.Vertices.Add(Vector4.UnitW);
        geometry.MarkDirty(GeometryBufferType.Vertex);
        for (ulong frame = 4; frame < 7; ++frame)
        {
            scene.Update(frame);
        }
        Assert.IsTrue(compute.HasOutput(geometry), "Another point count is another attempt.");
    }

    /// <summary>The renderer must report whether something fills the buffers, also in the first frame.</summary>
    [TestMethod]
    public void OriginalPoints_AreDrawn_WithoutPointComputeNode()
    {
        using var context = new MockContext();
        context.Initialize();
        using var engine = EngineBuilder
            .Create(context)
            .WithDefaultNodes(false)
            .RenderToCustomTarget(Format.RGBA_UN8)
            .Build();
        using var world = engine.CreateWorldDataProvider();
        Assert.IsTrue(world.Initialize());
        using var viewport = engine.CreateRenderContext();
        viewport.Initialize();
        viewport.WindowSize = new Size(32, 32);
        using var compute = new PointCompute(Shader);
        var geometry = CreateGeometry();
        engine.Add(geometry);
        _ = new PointCloudNode(world.World, "Points") { Geometry = geometry, Compute = compute };
        var node = engine.GetRenderNode<PointComputeNode>()!;

        node.Enabled = false;
        Render();
        Assert.IsFalse(compute.HasOutput(geometry));
        node.Enabled = true;
        Render();
        Assert.IsTrue(compute.HasOutput(geometry));
        engine.RemoveNode(node);
        Render();
        Assert.IsFalse(compute.HasOutput(geometry));

        void Render()
        {
            engine.BeginFrame();
            engine.Submit(engine.RenderOffscreen(viewport, world, TextureHandle.Null), TextureHandle.Null);
        }
    }

    [TestMethod]
    public void DisabledNode_IsNotComputed()
    {
        using var scene = new Scene();
        using var compute = new PointCompute(Shader);
        var node = scene.AddCloud(scene.AddGeometry(), compute);
        node.Enabled = false;
        Assert.AreEqual(0, scene.Update(1));
        node.Enabled = true;
        Assert.AreEqual(1, scene.Update(2));
    }

    [TestMethod]
    [DataRow(1u, 1u)]
    [DataRow(64u, 1u)]
    [DataRow(65u, 2u)]
    [DataRow(GpuPointCompute.MaxPointsPerDispatch, 65535u)]
    public void GroupSize_CoversAllPoints(uint points, uint groups)
    {
        Assert.AreEqual(groups, GpuPointCompute.GetGroupSize(points));
    }

    [TestMethod]
    public void PushConstants_FitIntoTheGuaranteedSize()
    {
        Assert.IsTrue(Marshal.SizeOf<PointComputePC>() <= 128);
    }

    // ---- GPU ----

    private const int Size = 96;

    /// <summary>Renders frames of one cloud and passes the viewport and its pixels to <paramref name="check"/>.</summary>
    private static void Render(
        PointCompute compute,
        Vector4[] points,
        Action<RenderContext, PointCloudNode, byte[]> check
    )
    {
        using var context = VulkanBuilder.CreateHeadless(
            new VulkanContextConfig { TerminateOnValidationError = true }
        );
        using var ownedCompute = compute; // Disposed before the context
        using var engine = EngineBuilder
            .Create(context)
            .WithDefaultNodes(false)
            .RenderToCustomTarget(Format.RGBA_UN8)
            .Build();
        using var world = engine.CreateWorldDataProvider();
        Assert.IsTrue(world.Initialize());
        var viewport = engine.CreateRenderContext();
        viewport.Initialize();
        using var target = context.CreateRenderTarget2D(Format.RGBA_UN8, Size, Size, debugName: "Target");
        try
        {
            var geometry = new Geometry();
            foreach (var point in points)
            {
                geometry.Vertices.Add(point);
            }
            engine.Add(geometry);
            var node = new PointCloudNode(world.World, "Points")
            {
                Geometry = geometry,
                Hitable = true,
                Compute = compute,
                Size = 0.8f,
            };
            var camera = new PerspectiveCamera
            {
                Position = new Vector3(0, 0, 8),
                Target = Vector3.Zero,
                FarPlane = 100,
            };
            for (var i = 0; i < 3; ++i)
            {
                viewport.Update(new Size(Size, Size), camera);
                engine.BeginFrame();
                engine.Submit(engine.RenderOffscreen(viewport, world, target), TextureHandle.Null);
            }
            context.WaitAll();
            var pixels = new byte[Size * Size * 4];
            var handle = GCHandle.Alloc(pixels, GCHandleType.Pinned);
            try
            {
                context
                    .Download(
                        target,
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
            check(viewport, node, pixels);
        }
        finally
        {
            context.WaitAll();
            viewport.Teardown();
        }
    }

    private static (int X, int Y) Project(RenderContext viewport, Vector3 position)
    {
        var clip = Vector4.Transform(new Vector4(position, 1), viewport.CameraParams.ViewProjection);
        return (
            (int)((clip.X / clip.W * 0.5f + 0.5f) * Size),
            (int)((0.5f - clip.Y / clip.W * 0.5f) * Size)
        );
    }

    private static bool TryPick(RenderContext viewport, Vector3 position, out PickingResult hit)
    {
        var (x, y) = Project(viewport, position);
        return viewport.TryPick(x, y, out hit);
    }

    private static (byte R, byte G) GetColor(RenderContext viewport, byte[] pixels, Vector3 position)
    {
        var (x, y) = Project(viewport, position);
        var i = (y * Size + x) * 4;
        return (pixels[i], pixels[i + 1]);
    }

    [TestMethod]
    [TestCategory("GPURequired")]
    [TestCategory("Integration")]
    public void ComputedPoints_AreDrawnAtTheirNewPosition()
    {
        // The original points are outside the view, so they would also be culled
        var compute = new PointCompute(
            new PointComputeShader(
                "Move",
                """
                    position = getSourcePosition(getPointCount() - 1u - index) + offset() + getParameter(3).xyz;
                    if (index < getPointCount()) { if (color.r > 0.0) { color = vec4(1.0, 0.0, 0.0, 1.0); }}
                """,
                "vec3 offset() { return vec3(-100.0, 0.0, 0.0); }"
            )
        )
        {
            Parameter3 = new Vector4(0, 1, 0, 0),
        };
        Render(
            compute,
            [new(98, 0, 0, 1), new(102, 0, 0, 1)],
            (viewport, node, pixels) =>
            {
                // The shader swaps the points
                Assert.IsTrue(TryPick(viewport, new Vector3(2, 1, 0), out var hit));
                Assert.AreEqual(node.Entity, hit.Entity);
                Assert.AreEqual(0u, hit.InstanceId);
                Assert.IsTrue(TryPick(viewport, new Vector3(-2, 1, 0), out hit));
                Assert.AreEqual(1u, hit.InstanceId);
                Assert.IsFalse(TryPick(viewport, new Vector3(0, -2, 0), out _));
                // The original color is white
                var (r, g) = GetColor(viewport, pixels, new Vector3(2, 1, 0));
                Assert.IsTrue(r > 100 && g < 50, $"Not red: {r}, {g}");
            }
        );
    }

    [TestMethod]
    [TestCategory("GPURequired")]
    [TestCategory("Integration")]
    public void BrokenShader_DrawsTheOriginalPoints()
    {
        var compute = new PointCompute(new PointComputeShader("Broken", "position = notDeclared;"));
        Render(
            compute,
            [new(1, 0, 0, 1)],
            (viewport, node, _) =>
            {
                Assert.IsFalse(compute.HasOutput(node.Geometry));
                Assert.IsTrue(TryPick(viewport, new Vector3(1, 0, 0), out var hit));
                Assert.AreEqual(node.Entity, hit.Entity);
            }
        );
    }

    /// <summary>Compares the output buffers with the CPU, including the colors and a partly used work group.</summary>
    [TestMethod]
    [TestCategory("GPURequired")]
    [TestCategory("Integration")]
    public void Shader_WritesPositionsAndColors()
    {
        const int count = 70;
        const int first = 3;
        using var context = VulkanBuilder.CreateHeadless(
            new VulkanContextConfig { TerminateOnValidationError = true }
        );
        using var manager = new PointComputeManager(context);
        var pipeline = manager.GetPipeline(
            new PointComputeShader(
                "Readback",
                """
                    position += vec3(getTime(), getDeltaTime(), float(index));
                    color *= getParameter(1);
                """
            )
        );
        Assert.IsTrue(pipeline.Valid);
        var source = Enumerable.Range(0, count).Select(i => new Vector4(i, 2f * i, 0, 1)).ToArray();
        var colors = Enumerable.Range(0, count).Select(i => new Vector4(i, 1, 1, 1)).ToArray();
        using var srcVertices = CreateBuffer(source);
        using var srcColors = CreateBuffer(colors);
        using var dstVertices = CreateBuffer(new Vector4[count]);
        using var dstColors = CreateBuffer(new Vector4[count]);

        var cmdBuf = context.AcquireCommandBuffer();
        cmdBuf.BindComputePipeline(pipeline);
        cmdBuf.PushConstants(
            new PointComputePC
            {
                Parameter1 = new Vector4(0.5f, 1, 1, 1),
                SrcVertexAddress = srcVertices.Buffer.GpuAddress,
                SrcColorAddress = srcColors.Buffer.GpuAddress,
                DstVertexAddress = dstVertices.Buffer.GpuAddress,
                DstColorAddress = dstColors.Buffer.GpuAddress,
                FirstPoint = first,
                PointCount = count,
                Time = 10,
                DeltaTime = 0.25f,
            }
        );
        cmdBuf.DispatchThreadGroups(
            new Dimensions(GpuPointCompute.GetGroupSize(count - first), 1, 1),
            Dependencies.Empty
        );
        context.Wait(context.Submit(cmdBuf, TextureHandle.Null));

        var positions = Read(dstVertices);
        var result = Read(dstColors);
        for (var i = 0; i < count; ++i)
        {
            var computed = i >= first;
            Assert.AreEqual(computed ? new Vector4(i + 10, 2f * i + 0.25f, i, 1) : default, positions[i], $"{i}");
            Assert.AreEqual(computed ? new Vector4(i * 0.5f, 1, 1, 1) : default, result[i], $"{i}");
        }

        ElementBuffer<Vector4> CreateBuffer(Vector4[] data)
        {
            var buffer = new ElementBuffer<Vector4>(context, count, BufferUsageBits.Storage, hostVisible: true);
            Assert.AreEqual(ResultCode.Ok, buffer.Upload(data, 0, count, 0));
            return buffer;
        }

        Vector4[] Read(ElementBuffer<Vector4> buffer)
        {
            var data = new Vector4[count];
            var handle = GCHandle.Alloc(data, GCHandleType.Pinned);
            try
            {
                Assert.AreEqual(
                    ResultCode.Ok,
                    context.GetBufferSubData(
                        buffer.Buffer,
                        0,
                        (uint)(count * Marshal.SizeOf<Vector4>()),
                        handle.AddrOfPinnedObject()
                    )
                );
            }
            finally
            {
                handle.Free();
            }
            return data;
        }
    }
}
