using System.Runtime.InteropServices;
using HelixToolkit.Nex.ECS;
using HelixToolkit.Nex.ECS.Utils;
using HelixToolkit.Nex.Engine.Data;
using HelixToolkit.Nex.Geometries;
using HelixToolkit.Nex.Rendering.Components;
using HelixToolkit.Nex.Repository;
using HelixToolkit.Nex.Scene;
using HelixToolkit.Nex.Shaders;
using TextureHandle = HelixToolkit.Nex.Handle<HelixToolkit.Nex.Graphics.Texture>;

namespace HelixToolkit.Nex.Engine.Tests;

/// <summary>
/// The world data that patches its GPU ring buffers in place (<see cref="SceneState"/> node infos and
/// the incremental path of the draw streams, issue #176) must write a slot no submit in flight may read,
/// and must leave every slot it advances to complete, on the mock context with frames held in flight.
/// </summary>
[TestClass]
public sealed class PerFrameRingRetirementTests
{
    private const int FramesInFlight = 2;

    private sealed record Frame(SubmitHandle Handle, List<(BufferHandle Buffer, byte[] Bytes)> Reads);

    private static byte[] Download(MockContext context, BufferHandle buffer, int size)
    {
        var bytes = new byte[size];
        var pin = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        try
        {
            Assert.AreEqual(ResultCode.Ok, context.Download(buffer, pin.AddrOfPinnedObject(), (uint)size));
        }
        finally
        {
            pin.Free();
        }
        return bytes;
    }

    private static byte[] ToBytes<T>(ReadOnlySpan<T> values)
        where T : unmanaged
    {
        return MemoryMarshal.AsBytes(values).ToArray();
    }

    private static void BeginFrame(MockContext context, Queue<Frame> inFlight)
    {
        // Engine.BeginFrame waits for the submit MaxFrameInFlight frames back.
        while (inFlight.Count >= FramesInFlight)
        {
            context.CompleteSubmit(inFlight.Dequeue().Handle);
        }
    }

    private static void AssertInFlightFramesIntact(MockContext context, Queue<Frame> inFlight)
    {
        foreach (var frame in inFlight)
        {
            foreach (var (buffer, bytes) in frame.Reads)
            {
                CollectionAssert.AreEqual(
                    bytes,
                    Download(context, buffer, bytes.Length),
                    "A ring slot read by a submit still in flight was overwritten."
                );
            }
        }
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(3)]
    public void SceneState_PartialUpdates_NeverOverwriteInFlightSlots_AndKeepSlotsComplete(int updatesPerSubmit)
    {
        using var context = new MockContext { CompleteSubmitsImmediately = false };
        Assert.AreEqual(ResultCode.Ok, context.Initialize());
        using World world = World.CreateWorld();
        var nodes = new List<Node>();
        for (var i = 0; i < 4; ++i)
        {
            var node = new Node(world, $"Node{i}") { IsRenderable = true };
            nodes.Add(node);
        }
        using var sceneState = new SceneState(context, world);
        Assert.AreEqual(ResultCode.Ok, sceneState.Initialize());

        var inFlight = new Queue<Frame>();
        var stride = (int)sceneState.Stride;
        for (var f = 0; f < 10; ++f)
        {
            BeginFrame(context, inFlight);
            var cmd = context.AcquireCommandBuffer();
            var reads = new List<(BufferHandle, byte[])>();
            for (var u = 0; u < updatesPerSubmit; ++u)
            {
                // Move one node per update (a different one each time), like an animation would.
                var moved = nodes[(f * updatesPerSubmit + u) % nodes.Count];
                moved.SetWorldTransform(new WorldTransform(Matrix4x4.CreateTranslation(f, u, 1)));
                Assert.IsTrue(sceneState.Update());

                // The slot now current must hold every node's current data, not only the patch.
                var bytes = Download(context, sceneState.Buffer, stride * nodes.Count);
                var infos = MemoryMarshal.Cast<byte, GpuNodeInfo>(bytes);
                foreach (var node in nodes)
                {
                    var found = false;
                    foreach (var info in infos)
                    {
                        if (info.EntityId == (uint)node.Entity.Id)
                        {
                            found = true;
                            Assert.AreEqual(
                                node.WorldTransform.Value,
                                info.Transform,
                                $"Frame {f}, update {u}: node {node.Entity.Id} is stale in the current slot."
                            );
                        }
                    }
                    Assert.IsTrue(found, $"Frame {f}, update {u}: node {node.Entity.Id} is missing from the current slot.");
                }
                reads.Add((sceneState.Buffer, bytes));
            }
            AssertInFlightFramesIntact(context, inFlight);
            inFlight.Enqueue(new Frame(context.Submit(cmd, TextureHandle.Null, default), reads));
        }
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(3)]
    public void DrawStream_IncrementalUpdates_NeverOverwriteInFlightSlots_AndKeepSlotsComplete(int updatesPerSubmit)
    {
        // Issue #176: the incremental path wrote the changed draw into the slot the previous submit
        // was still reading, without advancing the ring.
        using var context = new MockContext { CompleteSubmitsImmediately = false };
        Assert.AreEqual(ResultCode.Ok, context.Initialize());
        using World world = World.CreateWorld();
        using var geometryManager = new GeometryManager(context);
        using var samplers = new SamplerRepository(context);
        using var drawStream = new LineDrawStream(
            context,
            world,
            DrawStreamType.Line,
            DrawStreamName.StaticHitable
        );
        Assert.AreEqual(ResultCode.Ok, drawStream.Initialize());

        var lines = new List<LineNode>();
        for (var i = 0; i < 3; ++i)
        {
            var geometry = new Geometry(
                [new Vector4(0, 0, 0, 1), new Vector4(1, i, 0, 1)],
                Topology.Line
            );
            Assert.IsTrue(geometryManager.Add(geometry).Valid);
            var line = new LineNode(world, $"Line{i}") { Geometry = geometry };
            drawStream.EntityAdded(line.Entity);
            lines.Add(line);
        }
        geometryManager.UpdateDirtyBuffers(context);
        Assert.IsTrue(drawStream.Update(), "The initial rebuild failed.");

        var inFlight = new Queue<Frame>();
        var stride = (int)drawStream.Stride;
        for (var f = 0; f < 10; ++f)
        {
            BeginFrame(context, inFlight);
            var cmd = context.AcquireCommandBuffer();
            var reads = new List<(BufferHandle, byte[])>();
            for (var u = 0; u < updatesPerSubmit; ++u)
            {
                var changed = lines[(f * updatesPerSubmit + u) % lines.Count];
                changed.Sampler = samplers.GetOrCreate($"Sampler{f}_{u}", SamplerStateDesc.LinearClamp);
                drawStream.EntityChanged(changed.Entity, new EntityChangedEvent(changed.Entity, default));
                Assert.IsTrue(drawStream.Update());

                var count = (int)drawStream.Count;
                Assert.AreEqual(lines.Count, count);
                var expected = new LineDraw[count];
                for (var i = 0; i < count; ++i)
                {
                    Assert.IsTrue(drawStream.TryGetDraw(i, out expected[i]));
                }
                Assert.AreEqual(
                    changed.Sampler.GetHandle().Index,
                    drawStream.GetDraw(changed.Entity).Draw.SamplerId,
                    "The incremental update did not reach the CPU draw."
                );
                var bytes = Download(context, drawStream.Buffer, stride * count);
                CollectionAssert.AreEqual(
                    ToBytes<LineDraw>(expected),
                    bytes,
                    $"Frame {f}, update {u}: the current draw slot is incomplete or stale."
                );
                reads.Add((drawStream.Buffer, bytes));
            }
            AssertInFlightFramesIntact(context, inFlight);
            inFlight.Enqueue(new Frame(context.Submit(cmd, TextureHandle.Null, default), reads));
        }
    }
}
