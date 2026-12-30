using Vortice.Vulkan;
using BufferHandle = HelixToolkit.Nex.Handle<HelixToolkit.Nex.Graphics.Buffer>;
using TextureHandle = HelixToolkit.Nex.Handle<HelixToolkit.Nex.Graphics.Texture>;
using VK = Vortice.Vulkan.Vulkan;

namespace HelixToolkit.Nex.Tests.Vulkan;

/// <summary>
/// The state after a wait timed out, and resources released while the GPU still uses them.
/// </summary>
[TestClass]
[DoNotParallelize] // Changes the global timeout
[TestCategory("GPURequired")]
public sealed class GpuWaitRecoveryTests
{
    private static VulkanContext CreateContext() =>
        (VulkanContext)
            VulkanBuilder.CreateHeadless(
                new VulkanContextConfig { TerminateOnValidationError = true }
            );

    /// <summary>A submit that does not complete until <see cref="Complete"/> is called.</summary>
    private sealed class BlockedSubmit : IDisposable
    {
        private readonly VulkanContext _context;
        private readonly VkSemaphore _semaphore;
        private readonly TimeSpan _timeout = GraphicsSettings.GpuWaitTimeout;
        private bool _completed;
        public SubmitHandle Handle { get; }

        public BlockedSubmit(VulkanContext context, VulkanImmediateCommands commands)
        {
            _context = context;
            _semaphore = context.CreateSemaphoreTimeline(0, "Semaphore: blocked submit");
            var commandBuffer = commands.Acquire();
            commands.WaitSemaphore(_semaphore, 1);
            Handle = commands.Submit(commandBuffer);
            GraphicsSettings.GpuWaitTimeout = TimeSpan.FromMilliseconds(50);
        }

        public unsafe void Complete()
        {
            if (_completed)
            {
                return;
            }
            _completed = true;
            GraphicsSettings.GpuWaitTimeout = _timeout;
            VkSemaphoreSignalInfo info = new() { semaphore = _semaphore, value = 1 };
            _context.DeviceApi.vkSignalSemaphore(&info).CheckResult();
        }

        public unsafe void Dispose()
        {
            Complete();
            _context.WaitDeviceIdle();
            _context.DeviceApi.vkDestroySemaphore(_semaphore, null);
        }
    }

    [TestMethod]
    public void TimedOutWait_LeavesTheContextUsable()
    {
        using var context = CreateContext();
        using var blocked = new BlockedSubmit(context, context.Immediate!);
        var released = 0;
        context.DeferredTask(() => ++released, blocked.Handle);

        Assert.ThrowsExactly<GpuWaitTimeoutException>(() => context.Wait(blocked.Handle));
        Assert.ThrowsExactly<GpuWaitTimeoutException>(() => context.WaitAll());
        Assert.ThrowsExactly<GpuWaitTimeoutException>(context.WaitDeferredTasks);
        Assert.IsFalse(context.IsReady(blocked.Handle));
        Assert.AreEqual(0, released);

        blocked.Complete();
        context.Wait(blocked.Handle);
        context.WaitDeferredTasks();
        Assert.AreEqual(1, released);
        for (var i = 0; i < 100; ++i)
        {
            context.Submit(context.AcquireCommandBuffer(), TextureHandle.Null, default);
        }
        context.WaitAll();
    }

    [TestMethod]
    public void WaitedBuffer_CanBeRecordedWhileOthersAreRecycled()
    {
        using var context = CreateContext();
        var commands = context.Immediate!;
        // The buffer that is waited for is not the oldest one in flight
        commands.Submit(commands.Acquire());
        commands.Submit(commands.Acquire());
        commands.Wait(commands.Submit(commands.Acquire()));

        // Reuses the buffer that was waited for, like a frame that generates many mipmaps
        var frame = commands.Acquire();
        for (var i = 0; i < 100; ++i)
        {
            commands.Submit(commands.Acquire());
        }
        commands.Wait(commands.Submit(frame));
    }

    [TestMethod]
    public void WaitForIdle_TimesOut_WhenAnUploadHangs()
    {
        using var context = CreateContext();
        using var blocked = new BlockedSubmit(context, context.UploadImmediate!);

        // vkDeviceWaitIdle would block forever
        Assert.ThrowsExactly<GpuWaitTimeoutException>(() => context.Wait(SubmitHandle.Null));

        blocked.Complete();
        context.Wait(SubmitHandle.Null);
    }

    [TestMethod]
    public void ReleasedResources_WaitForRenderAndUploadSubmits()
    {
        using var context = CreateContext();
        Assert.AreNotSame(context.Immediate, context.UploadImmediate);
        foreach (var commands in new[] { context.Immediate!, context.UploadImmediate! })
        {
            using var blocked = new BlockedSubmit(context, commands);
            var released = 0;
            context.RunWhenUnused(() => ++released);
            context.ProcessDeferredTasks();
            Assert.AreEqual(0, released, "The GPU still uses the resource.");

            blocked.Complete();
            context.WaitDeferredTasks();
            Assert.AreEqual(1, released);
            context.WaitAll();
            context.RunWhenUnused(() => ++released);
            Assert.AreEqual(2, released, "Nothing is in flight.");
        }
    }

    [TestMethod]
    public unsafe void BufferDestroyedDuringATransfer_LivesUntilItEnds()
    {
        using var context = CreateContext();
        context
            .CreateBuffer(
                new BufferDesc { DataSize = 256, Usage = BufferUsageBits.Storage },
                out var resource,
                "Transfer target"
            )
            .CheckResult();
        var buffer = context.BuffersPool.Get(resource.Handle)!;
        Assert.IsTrue(buffer.TryBeginTransfer());

        resource.Dispose();
        context.WaitDeferredTasks();

        Assert.IsFalse(buffer.TryBeginTransfer());
        // The validation layer rejects a destroyed buffer
        var commandBuffer = (CommandBuffer)context.AcquireCommandBuffer();
        context.DeviceApi.vkCmdFillBuffer(commandBuffer.CmdBuffer, buffer.VkBuffer, 0, 256, 1);
        context.Submit(commandBuffer, TextureHandle.Null, default);
        buffer.EndTransfer();
        context.WaitDeferredTasks();
    }

    [TestMethod]
    public void GrowingTheStagingBuffer_DoesNotWaitForTheRenderThread()
    {
        using var context = CreateContext();
        var data = new byte[100 * 1024 * 1024];
        context
            .CreateBuffer(
                new BufferDesc { DataSize = (uint)data.Length, Usage = BufferUsageBits.Storage },
                out var buffer,
                "Upload target"
            )
            .CheckResult();
        using (buffer)
        {
            // Released resources wait for the submit of the frame being recorded
            var recording = context.AcquireCommandBuffer();
            context.DeferredTask(() => { });
            var uploads = Task.Run(() =>
            {
                Upload(context, buffer.Handle, data, 60 * 1024 * 1024);
                Upload(context, buffer.Handle, data, data.Length);
            });
            var finished = uploads.Wait(TimeSpan.FromSeconds(10));
            context.Submit(recording, TextureHandle.Null, default);

            Assert.IsTrue(finished, "The upload waited for the frame.");
            context.Wait(SubmitHandle.Null);
        }
    }

    [TestMethod]
    public void GrowingTheStagingBuffer_DoesNotWaitForAHungFrame()
    {
        using var context = CreateContext();
        var data = new byte[60 * 1024 * 1024];
        context
            .CreateBuffer(
                new BufferDesc { DataSize = (uint)data.Length, Usage = BufferUsageBits.Storage },
                out var buffer,
                "Upload target"
            )
            .CheckResult();
        using (buffer)
        {
            using var blocked = new BlockedSubmit(context, context.Immediate!);
            GraphicsSettings.GpuWaitTimeout = TimeSpan.FromSeconds(10); // Enough for the upload
            var upload = Task.Run(() => Upload(context, buffer.Handle, data, data.Length));
            var finished = upload.Wait(TimeSpan.FromSeconds(8));
            blocked.Complete();
            upload.Wait();

            Assert.IsTrue(finished, "The upload waited for work that is not its own.");
        }
    }

    [TestMethod]
    public void TextureDestroyedDuringATransfer_LivesUntilItEnds()
    {
        using var context = CreateContext();
        context
            .CreateTexture(
                new TextureDesc
                {
                    Type = TextureType.Texture2D,
                    Format = Format.RGBA_UN8,
                    Dimensions = new(16, 16, 1),
                    Usage = TextureUsageBits.Sampled,
                },
                out var resource,
                "Transfer target"
            )
            .CheckResult();
        var image = context.TexturesPool.Get(resource.Handle)!;
        Assert.IsTrue(image.TryBeginTransfer());
        var before = context.DeferredTaskCount;

        resource.Dispose();

        Assert.IsFalse(image.TryBeginTransfer());
        Assert.AreEqual(before, context.DeferredTaskCount, "The image is about to be destroyed.");
        image.EndTransfer();
        Assert.IsTrue(context.DeferredTaskCount > before, "The image leaks.");
        context.WaitDeferredTasks();
    }

    [TestMethod]
    [Timeout(60000)]
    public void UploadWithoutFreeCommandBuffer_KeepsItsStagingRegion()
    {
        using var context = CreateContext();
        var data = new byte[16 * 1024 * 1024]; // The whole staging buffer
        context
            .CreateBuffer(
                new BufferDesc { DataSize = (uint)data.Length, Usage = BufferUsageBits.Storage },
                out var buffer,
                "Upload target"
            )
            .CheckResult();
        using (buffer)
        {
            Upload(context, buffer.Handle, data, data.Length);
            var commands = context.UploadImmediate!;
            commands.WaitAll();
            var acquired = Enumerable
                .Range(0, (int)VulkanImmediateCommands.KUploadCommandBuffers)
                .Select(_ => commands.Acquire())
                .ToArray();
            using (HxDebug.TemporarilyDisableAsserts())
            {
                Assert.ThrowsExactly<InvalidOperationException>(() =>
                    Upload(context, buffer.Handle, data, data.Length)
                );
            }
            foreach (var commandBuffer in acquired)
            {
                commands.Discard(commandBuffer);
            }

            Upload(context, buffer.Handle, data, data.Length);
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public unsafe void ResourcesWhoseUploadThrows_AreDestroyed()
    {
        using var context = CreateContext();
        var data = new byte[64];
        var commands = context.UploadImmediate!;
        commands.WaitAll();
        var acquired = Enumerable
            .Range(0, (int)VulkanImmediateCommands.KUploadCommandBuffers)
            .Select(_ => commands.Acquire())
            .ToArray();
        var numTextures = context.TexturesPool.Count;
        fixed (byte* p = data)
        {
            var source = (nint)p;
            using (HxDebug.TemporarilyDisableAsserts())
            {
                // The first one also creates the staging buffer
                ThrowWhenCreatingBuffer();
                var numBuffers = context.BuffersPool.Count;
                ThrowWhenCreatingBuffer();
                Assert.AreEqual(numBuffers, context.BuffersPool.Count);

                Assert.ThrowsExactly<InvalidOperationException>(() =>
                    context.CreateTexture(
                        new TextureDesc
                        {
                            Type = TextureType.Texture2D,
                            Format = Format.RGBA_UN8,
                            Dimensions = new(4, 4, 1),
                            Usage = TextureUsageBits.Sampled,
                            Data = source,
                            DataSize = (uint)data.Length,
                        },
                        out _,
                        "Texture"
                    )
                );
            }
            Assert.AreEqual(numTextures, context.TexturesPool.Count);

            void ThrowWhenCreatingBuffer() =>
                Assert.ThrowsExactly<InvalidOperationException>(() =>
                    context.CreateBuffer(
                        new BufferDesc
                        {
                            DataSize = (uint)data.Length,
                            Usage = BufferUsageBits.Storage,
                            Data = source,
                        },
                        out _,
                        "Buffer"
                    )
                );
        }
        foreach (var commandBuffer in acquired)
        {
            commands.Discard(commandBuffer);
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public void TextureCreatedDuringADescriptorUpdate_IsNotForgotten()
    {
        using var context = CreateContext();
        using var first = CreateTexture(context);
        using var blocked = new BlockedSubmit(context, context.Immediate!);
        GraphicsSettings.GpuWaitTimeout = TimeSpan.FromSeconds(30);
        // Collects the textures, then waits for the GPU
        var update = Task.Factory.StartNew(
            context.CheckAndUpdateDescriptorSets,
            TaskCreationOptions.LongRunning
        );
        Assert.IsTrue(
            SpinWait.SpinUntil(() => !context.AwaitingCreation, TimeSpan.FromSeconds(20)),
            "The update did not start."
        );

        using var second = CreateTexture(context);
        blocked.Complete();
        update.Wait();

        Assert.IsTrue(context.AwaitingCreation, "The new texture has no descriptor.");
        context.CheckAndUpdateDescriptorSets();
        Assert.IsFalse(context.AwaitingCreation);
    }

    [TestMethod]
    [Timeout(60000)]
    public void TimedOutDescriptorUpdate_IsRepeated()
    {
        using var context = CreateContext();
        using var texture = CreateTexture(context);
        using var blocked = new BlockedSubmit(context, context.Immediate!);

        Assert.ThrowsExactly<GpuWaitTimeoutException>(context.CheckAndUpdateDescriptorSets);

        Assert.IsTrue(context.AwaitingCreation);
    }

    private static TextureResource CreateTexture(VulkanContext context)
    {
        context
            .CreateTexture(
                new TextureDesc
                {
                    Type = TextureType.Texture2D,
                    Format = Format.RGBA_UN8,
                    Dimensions = new(16, 16, 1),
                    Usage = TextureUsageBits.Sampled,
                },
                out var texture,
                "Texture"
            )
            .CheckResult();
        return texture;
    }

    private static unsafe void Upload(VulkanContext context, BufferHandle buffer, byte[] data, int size)
    {
        fixed (byte* source = data)
        {
            context.Upload(buffer, 0, (nint)source, (uint)size).CheckResult();
        }
    }
}
