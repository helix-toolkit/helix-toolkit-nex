using System.Runtime.InteropServices;
using HelixToolkit.Nex.Graphics.Mock;
using BufferHandle = HelixToolkit.Nex.Handle<HelixToolkit.Nex.Graphics.Buffer>;
using TextureHandle = HelixToolkit.Nex.Handle<HelixToolkit.Nex.Graphics.Texture>;

namespace HelixToolkit.Nex.Graphics.Tests;

/// <summary>
/// Ring buffers must never overwrite a slot that a submit still in flight may read, however many
/// times they advance per submit (for example several render contexts recorded into one command
/// buffer, or several views per render). The mock context holds submits in flight until the test
/// completes them, the way <c>Engine.BeginFrame</c> waits for the frame <c>MaxFrameInFlight</c>
/// submits back.
/// </summary>
[TestClass]
public sealed class RingBufferRetirementTests
{
    private const int FramesInFlight = 2;

    /// <summary>
    /// What a submitted frame read: each buffer and the value it held when the frame was submitted.
    /// </summary>
    private sealed record Frame(SubmitHandle Handle, List<(BufferHandle Buffer, int Value)> Reads);

    private static MockContext CreateContext(bool completeImmediately = false)
    {
        var context = new MockContext { CompleteSubmitsImmediately = completeImmediately };
        Assert.AreEqual(ResultCode.Ok, context.Initialize());
        return context;
    }

    private static int ReadInt(MockContext context, BufferHandle buffer)
    {
        var data = new int[1];
        var pin = GCHandle.Alloc(data, GCHandleType.Pinned);
        try
        {
            Assert.AreEqual(ResultCode.Ok, context.Download(buffer, pin.AddrOfPinnedObject(), sizeof(int)));
        }
        finally
        {
            pin.Free();
        }
        return data[0];
    }

    /// <summary>
    /// Waits, like <c>Engine.BeginFrame</c>, until fewer than <see cref="FramesInFlight"/> frames are in
    /// flight.
    /// </summary>
    private static void BeginFrame(MockContext context, Queue<Frame> inFlight)
    {
        while (inFlight.Count >= FramesInFlight)
        {
            context.CompleteSubmit(inFlight.Dequeue().Handle);
        }
    }

    private static void AssertInFlightFramesIntact(MockContext context, Queue<Frame> inFlight)
    {
        foreach (var frame in inFlight)
        {
            foreach (var (buffer, value) in frame.Reads)
            {
                Assert.AreEqual(
                    value,
                    ReadInt(context, buffer),
                    "A slot read by a submit still in flight was overwritten."
                );
            }
        }
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(5)]
    public void RingFixSizeBuffer_SeveralAdvancesPerSubmit_NeverOverwritesInFlightSlots(int advancesPerSubmit)
    {
        using var context = CreateContext();
        using var ring = new RingFixSizeBuffer<int>(context, FramesInFlight, debugName: "Test");
        var inFlight = new Queue<Frame>();

        for (var f = 0; f < 12; ++f)
        {
            BeginFrame(context, inFlight);
            var cmd = context.AcquireCommandBuffer();
            var reads = new List<(BufferHandle, int)>();
            for (var a = 0; a < advancesPerSubmit; ++a)
            {
                var value = f * 100 + a + 1;
                Assert.AreEqual(ResultCode.Ok, ring.AdvanceAndUpdate(ref value));
                reads.Add((ring.Buffer, value));
            }
            // The writes of this frame must not have touched what earlier frames still read.
            AssertInFlightFramesIntact(context, inFlight);
            // Nor may one view of this frame overwrite another.
            foreach (var (buffer, value) in reads)
            {
                Assert.AreEqual(value, ReadInt(context, buffer), "A view overwrote another view of the same submit.");
            }
            inFlight.Enqueue(new Frame(context.Submit(cmd, TextureHandle.Null, default), reads));
        }
    }

    [TestMethod]
    public void RingFixSizeBuffer_StopsGrowingOnceItCoversTheWorkInFlight()
    {
        const int advancesPerSubmit = 5;
        using var context = CreateContext();
        using var ring = new RingFixSizeBuffer<int>(context, FramesInFlight, debugName: "Test");
        var inFlight = new Queue<Frame>();
        var sizes = new List<int>();

        for (var f = 0; f < 20; ++f)
        {
            BeginFrame(context, inFlight);
            var cmd = context.AcquireCommandBuffer();
            for (var a = 0; a < advancesPerSubmit; ++a)
            {
                var value = a;
                ring.AdvanceAndUpdate(ref value);
            }
            inFlight.Enqueue(new Frame(context.Submit(cmd, TextureHandle.Null, default), []));
            sizes.Add(ring.RingSize);
        }

        // Frames in flight plus the one being recorded, plus the slot current at the frame start.
        Assert.IsTrue(
            ring.RingSize <= advancesPerSubmit * (FramesInFlight + 1) + 1,
            $"Ring grew to {ring.RingSize} slots."
        );
        Assert.AreEqual(sizes[5], sizes[^1], "Ring kept growing in steady state.");
    }

    [TestMethod]
    public void RingFixSizeBuffer_CompletedSubmits_ReuseSlotsWithoutGrowing()
    {
        using var context = CreateContext(completeImmediately: true);
        using var ring = new RingFixSizeBuffer<int>(context, FramesInFlight, debugName: "Test");

        for (var f = 0; f < 10; ++f)
        {
            var cmd = context.AcquireCommandBuffer();
            var value = f;
            ring.AdvanceAndUpdate(ref value);
            context.Submit(cmd, TextureHandle.Null, default);
        }

        Assert.AreEqual(FramesInFlight, ring.RingSize);
    }

    [TestMethod]
    public void RingFixSizeBuffer_AdvancesWithoutSubmit_NeverReuseASlot()
    {
        // Every slot used since the last submit may be read by the command buffer still being recorded.
        using var context = CreateContext(completeImmediately: true);
        using var ring = new RingFixSizeBuffer<int>(context, 1, debugName: "Test");
        var buffers = new HashSet<BufferHandle> { ring.Buffer };
        for (var a = 0; a < 6; ++a)
        {
            ring.Advance();
            Assert.IsTrue(buffers.Add(ring.Buffer), "A slot was reused before its submit.");
        }
    }

    [TestMethod]
    public void RingElementBuffer_SeveralAdvancesPerSubmit_NeverOverwritesInFlightSlots()
    {
        using var context = CreateContext();
        using var ring = new RingElementBuffer<int>(context, FramesInFlight, 4, debugName: "Test");
        var inFlight = new Queue<Frame>();
        var data = new FastList<int>();

        for (var f = 0; f < 10; ++f)
        {
            BeginFrame(context, inFlight);
            var cmd = context.AcquireCommandBuffer();
            var reads = new List<(BufferHandle, int)>();
            for (var a = 0; a < 3; ++a)
            {
                data.Clear();
                data.Add(f * 100 + a + 1);
                ring.Advance();
                Assert.AreEqual(ResultCode.Ok, ring.Upload(data));
                reads.Add((ring.Buffer.Handle, data[0]));
            }
            AssertInFlightFramesIntact(context, inFlight);
            inFlight.Enqueue(new Frame(context.Submit(cmd, TextureHandle.Null, default), reads));
        }
    }

    [TestMethod]
    public void RingElementBuffer_CurrentVersion_TracksEachSlot()
    {
        using var context = CreateContext();
        using var ring = new RingElementBuffer<int>(context, 2, 4, debugName: "Test");
        Assert.AreEqual(0ul, ring.CurrentVersion);

        var cmd = context.AcquireCommandBuffer();
        ring.Advance();
        Assert.AreEqual(0ul, ring.CurrentVersion, "A slot never written has version 0.");
        ring.CurrentVersion = 7;
        var written = ring.Buffer.Handle;
        var first = context.Submit(cmd, TextureHandle.Null, default);

        // The other slot was current while the first submit was recorded, so the ring grows.
        cmd = context.AcquireCommandBuffer();
        ring.Advance();
        Assert.AreEqual(3, ring.RingSize);
        Assert.AreEqual(0ul, ring.CurrentVersion, "A fresh slot has version 0.");
        context.Submit(cmd, TextureHandle.Null, default);

        // Once everything completed, the ring comes back around to the slot written first.
        context.CompleteAllSubmits();
        var seen = false;
        for (var i = 0; i < ring.RingSize && !seen; ++i)
        {
            ring.Advance();
            if (ring.Buffer.Handle == written)
            {
                seen = true;
                Assert.AreEqual(7ul, ring.CurrentVersion, "A reused slot keeps its version.");
            }
        }
        Assert.IsTrue(seen);
        Assert.IsTrue(context.SubmitTimeline.IsCompleted(1));
        Assert.IsFalse(first.Empty);
    }

    [TestMethod]
    public void RingElementBuffer_AdvanceWithCopy_GrowingAtWrap_CopiesFromPreviousSlot()
    {
        using var context = CreateContext();
        using var ring = new RingElementBuffer<int>(context, 2, 4, debugName: "Test");
        var data = new FastList<int> { 42 };

        // Make the last slot current and fill it, keeping slot 0 in flight.
        var cmd = context.AcquireCommandBuffer();
        ring.Advance();
        Assert.AreEqual(1, ring.CurrentIndex);
        Assert.AreEqual(ResultCode.Ok, ring.Upload(data));
        var previous = ring.Buffer.Handle;
        context.Submit(cmd, TextureHandle.Null, default);

        // Wrapping to slot 0, still in flight, inserts a fresh slot before the previous one.
        var copyCmd = (MockCommandBuffer)context.AcquireCommandBuffer();
        Assert.IsTrue(ring.AdvanceWithCopy(copyCmd), "The previous slot held data to copy.");
        Assert.AreEqual(3, ring.RingSize);
        Assert.AreEqual(1, ring.Count);
        Assert.AreEqual(
            $"CopyBuffer(src={previous.Index}, dst={ring.Buffer.Handle.Index}, size={sizeof(int)})",
            copyCmd.RecordedCommands[^1]
        );
        context.Submit(copyCmd, TextureHandle.Null, default);
    }

    [TestMethod]
    public void SubmitTimeline_CompletesInSubmitOrder()
    {
        using var context = CreateContext();
        var timeline = context.SubmitTimeline;
        Assert.AreEqual(1ul, timeline.NextSerial);
        Assert.IsTrue(timeline.IsCompleted(0));
        Assert.IsFalse(timeline.IsCompleted(1), "A submit that has not happened is not complete.");

        var first = context.Submit(context.AcquireCommandBuffer(), TextureHandle.Null, default);
        var second = context.Submit(context.AcquireCommandBuffer(), TextureHandle.Null, default);
        Assert.AreEqual(3ul, timeline.NextSerial);
        Assert.IsFalse(timeline.IsCompleted(1));

        context.CompleteSubmit(second);
        Assert.IsFalse(timeline.IsCompleted(2), "Serial 2 is complete only once serial 1 is.");
        Assert.AreEqual(0ul, timeline.CompletedSerial);

        context.CompleteSubmit(first);
        Assert.IsTrue(timeline.IsCompleted(2));
        Assert.AreEqual(2ul, timeline.CompletedSerial);
    }

    [TestMethod]
    public void SubmitTimeline_WaitFor_WaitsOnlyForSubmittedWork()
    {
        using var context = CreateContext();
        var timeline = context.SubmitTimeline;
        context.Submit(context.AcquireCommandBuffer(), TextureHandle.Null, default);
        context.Submit(context.AcquireCommandBuffer(), TextureHandle.Null, default);

        Assert.IsTrue(timeline.WaitFor(1));
        Assert.IsTrue(timeline.IsCompleted(1));
        Assert.IsFalse(timeline.IsCompleted(2));
        Assert.AreEqual(1, context.PendingSubmitCount);
        Assert.IsFalse(timeline.WaitFor(timeline.NextSerial), "The submit being recorded cannot be waited for.");
    }
}
