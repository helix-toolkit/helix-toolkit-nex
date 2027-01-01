using TextureHandle = HelixToolkit.Nex.Handle<HelixToolkit.Nex.Graphics.Texture>;

namespace HelixToolkit.Nex.Tests.Vulkan;

/// <summary>
/// Abandoned command buffers and resources waiting for a submit.
/// </summary>
[TestClass]
[TestCategory("GPURequired")]
public sealed class CommandBufferDiscardTests
{
    private static VulkanContext CreateContext() =>
        (VulkanContext)
            VulkanBuilder.CreateHeadless(
                new VulkanContextConfig { TerminateOnValidationError = true }
            );

    [TestMethod]
    public void Discard_LetsOtherThreadsAcquire()
    {
        using var context = CreateContext();
        var abandoned = context.AcquireCommandBuffer();

        context.Discard(abandoned);
        context.Discard(abandoned); // No effect

        SubmitOnOtherThread(context);
        // More often than there are command buffers in the pool
        for (var i = 0; i < 100; ++i)
        {
            context.Discard(context.AcquireCommandBuffer());
        }
        SubmitOnOtherThread(context);
        context.WaitAll();
    }

    [TestMethod]
    public void Discard_OfASubmittedCommandBuffer_KeepsTheLockOfTheNextOne()
    {
        using var context = CreateContext();
        var submitted = context.AcquireCommandBuffer();
        context.Submit(submitted, TextureHandle.Null, default);
        var recording = context.AcquireCommandBuffer();

        context.Discard(submitted);

        Assert.IsTrue(context.Immediate!.IsRecordedByCurrentThread((CommandBuffer)recording));
        context.Submit(recording, TextureHandle.Null, default);
        context.WaitAll();
    }

    [TestMethod]
    public void Discard_MovesReleasedResourcesToTheLastSubmit()
    {
        using var context = CreateContext();
        var last = context.Submit(context.AcquireCommandBuffer(), TextureHandle.Null, default);
        var recording = (CommandBuffer)context.AcquireCommandBuffer();
        var released = 0;
        context.DeferredTask(() => ++released);
        Assert.AreEqual(recording.Handle.Handle, context.Immediate!.GetNextSubmitHandle().Handle);

        context.Discard(recording);

        Assert.AreEqual(last.Handle, context.Immediate.GetNextSubmitHandle().Handle);
        context.ProcessDeferredTasks();
        Assert.AreEqual(0, released, "The last submit may still use the resource.");
        context.WaitAll();
        context.ProcessDeferredTasks();
        Assert.AreEqual(1, released);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public unsafe void FailedSubmit_MovesReleasedResourcesToTheLastSubmit(bool keyedMutexPath)
    {
        using var context = CreateContext();
        var commands = context.Immediate!;
        var last = context.Submit(context.AcquireCommandBuffer(), TextureHandle.Null, default);
        var recording = (CommandBuffer)context.AcquireCommandBuffer();
        var released = 0;
        context.DeferredTask(() => ++released);
        recording.EndEncoding(); // Makes the submit fail

        try
        {
            _ = keyedMutexPath ? commands.SubmitV1(recording) : commands.Submit(recording);
            Assert.Fail("The submit should fail.");
        }
        catch (Exception e) when (e is not AssertFailedException) { }

        Assert.AreEqual(last.Handle, commands.GetNextSubmitHandle().Handle);
        context.ProcessDeferredTasks();
        Assert.AreEqual(0, released, "The last submit may still use the resource.");
        context.WaitAll();
        context.ProcessDeferredTasks();
        Assert.AreEqual(1, released);
        SubmitOnOtherThread(context);
        context.WaitAll();
    }

    [TestMethod]
    public void WaitDeferredTasks_RunsEveryTaskOnce_WhenOneThrows()
    {
        using var context = CreateContext();
        int first = 0,
            failing = 0,
            last = 0;
        context.DeferredTask(() => ++first);
        context.DeferredTask(() =>
        {
            ++failing;
            throw new InvalidOperationException();
        });
        context.DeferredTask(() => ++last);

        Assert.ThrowsExactly<InvalidOperationException>(context.WaitDeferredTasks);
        context.WaitDeferredTasks();

        Assert.AreEqual((1, 1, 1), (first, failing, last));
    }

    /// <summary>
    /// Without a dedicated transfer queue, uploads are submitted to the graphics queue.
    /// </summary>
    [TestMethod]
    public unsafe void TransferQueue_UploadsData()
    {
        using var context = CreateContext();
        var data = new byte[1024];
        new Random(1).NextBytes(data);
        context
            .CreateBuffer(
                new BufferDesc { DataSize = (uint)data.Length, Usage = BufferUsageBits.Storage },
                out var buffer,
                "Upload target"
            )
            .CheckResult();
        using (buffer)
        {
            // Not the queue of the context, which exists only with a dedicated transfer queue
            using (var queue = new VulkanTransferQueue(context))
            {
                var upload = queue.EnqueueBufferUpload(buffer.Handle, 0, data, (uint)data.Length).Task;
                Assert.IsTrue(upload.Wait(TimeSpan.FromSeconds(10)), "The upload never completed.");
                Assert.AreEqual(ResultCode.Ok, upload.Result.Result);
            }
            if (context.HasDedicatedTransferQueue)
            {
                return; // The graphics queue does not wait for the transfers of this second queue
            }
            var downloaded = new byte[data.Length];
            fixed (byte* p = downloaded)
            {
                context.Download(buffer.Handle, (nint)p, (uint)data.Length, 0).CheckResult();
            }
            CollectionAssert.AreEqual(data, downloaded);
        }
    }

    [TestMethod]
    public void Dispose_CompletesQueuedUploads()
    {
        using var context = CreateContext();
        var data = new byte[8 * 1024 * 1024];
        context
            .CreateBuffer(
                new BufferDesc { DataSize = (uint)data.Length, Usage = BufferUsageBits.Storage },
                out var buffer,
                "Upload target"
            )
            .CheckResult();
        using (buffer)
        {
            // Not the queue of the context, which exists only with a dedicated transfer queue
            var queue = new VulkanTransferQueue(context);
            using var idle = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            var blocker = Task.Factory.StartNew(
                () =>
                    queue.RunWhileIdle(() =>
                    {
                        idle.Set();
                        release.Wait();
                    }),
                TaskCreationOptions.LongRunning
            );
            idle.Wait();
            // The first upload cannot be submitted, so the others stay in the queue
            var uploads = Enumerable
                .Range(0, 16)
                .Select(_ => queue.EnqueueBufferUpload(buffer.Handle, 0, data, (uint)data.Length).Task)
                .ToArray();

            // The thread pool may be too busy to start it in time
            var dispose = Task.Factory.StartNew(queue.Dispose, TaskCreationOptions.LongRunning);
            Assert.IsTrue(SpinWait.SpinUntil(() => queue.IsDisposed, TimeSpan.FromSeconds(10)));
            release.Set();
            Assert.IsTrue(dispose.Wait(TimeSpan.FromSeconds(10)));
            blocker.Wait();

            Assert.IsTrue(Task.WaitAll(uploads, TimeSpan.FromSeconds(10)), "An upload never completed.");
            Assert.AreEqual(ResultCode.InvalidState, uploads[^1].Result.Result);
            var late = queue.EnqueueBufferUpload(buffer.Handle, 0, data, (uint)data.Length);
            Assert.IsTrue(late.IsCompleted);
            Assert.AreEqual(ResultCode.InvalidState, late.Result);
        }
    }

    private static void SubmitOnOtherThread(VulkanContext context)
    {
        var thread = new Thread(() =>
            context.Submit(context.AcquireCommandBuffer(), TextureHandle.Null, default)
        )
        {
            IsBackground = true,
        };
        thread.Start();
        Assert.IsTrue(thread.Join(TimeSpan.FromSeconds(10)), "The submit lock is still held.");
    }
}
