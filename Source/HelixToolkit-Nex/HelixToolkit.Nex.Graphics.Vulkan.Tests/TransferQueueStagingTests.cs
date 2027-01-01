using BufferHandle = HelixToolkit.Nex.Handle<HelixToolkit.Nex.Graphics.Buffer>;
using TextureHandle = HelixToolkit.Nex.Handle<HelixToolkit.Nex.Graphics.Texture>;

namespace HelixToolkit.Nex.Tests.Vulkan;

/// <summary>
/// Creation and growth of the staging buffer for asynchronous uploads.
/// </summary>
[TestClass]
[TestCategory("GPURequired")]
public sealed class TransferQueueStagingTests
{
    private const uint MiB = 1024 * 1024;

    private static VulkanContext CreateContext() =>
        (VulkanContext)
            VulkanBuilder.CreateHeadless(
                new VulkanContextConfig { TerminateOnValidationError = true }
            );

    [TestMethod]
    [Timeout(60000)]
    public void StagingBuffer_IsNotCreatedForTextures()
    {
        using var context = CreateContext();
        // Not the queue of the context, which exists only with a dedicated transfer queue
        using var queue = new VulkanTransferQueue(context);
        Assert.AreEqual(0ul, queue.StagingBufferSize);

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
                "Upload target"
            )
            .CheckResult();
        using (texture)
        {
            var data = new byte[16 * 16 * 4];
            var range = new TextureRangeDesc { Dimensions = new(16, 16, 1) };
            var upload = queue.EnqueueTextureUpload(texture.Handle, range, data, (uint)data.Length);
            Assert.AreEqual(ResultCode.Ok, upload.Task.Result.Result);
        }
        Assert.AreEqual(0ul, queue.StagingBufferSize);
    }

    [TestMethod]
    [Timeout(60000)]
    public unsafe void StagingBuffer_GrowsUpToTheLimit()
    {
        using var context = CreateContext();
        var data = new byte[72 * MiB];
        new Random(1).NextBytes(data);
        using (var buffer = CreateTarget(context, data))
        {
            using (var queue = new VulkanTransferQueue(context))
            {
                Upload(queue, buffer.Handle, data, 1024, MiB);
                Upload(queue, buffer.Handle, data, 5 * MiB, 8 * MiB);
                Upload(queue, buffer.Handle, data, 1024, 8 * MiB); // Does not shrink
                Upload(queue, buffer.Handle, data, 72 * MiB, 64 * MiB);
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
            Assert.IsTrue(data.AsSpan().SequenceEqual(downloaded));
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public void StagingBuffer_IsSmallerWhenMemoryIsShort()
    {
        using var context = CreateContext();
        var data = new byte[20 * MiB];
        using var buffer = CreateTarget(context, data);
        using var queue = new VulkanTransferQueue(context);
        Upload(queue, buffer.Handle, data, 1024, MiB);

        context.HostVisibleBufferLimit = 4 * MiB;
        Upload(queue, buffer.Handle, data, 20 * MiB, 4 * MiB);

        context.HostVisibleBufferLimit = 0;
        var failed = queue.EnqueueBufferUpload(buffer.Handle, 0, data, 20 * MiB);
        Assert.AreEqual(ResultCode.OutOfMemory, failed.Task.Result.Result);

        context.HostVisibleBufferLimit = ulong.MaxValue;
        Upload(queue, buffer.Handle, data, 20 * MiB, 32 * MiB);
    }

    /// <summary>
    /// The staging buffer of synchronous uploads, which is destroyed before the larger one is created.
    /// </summary>
    [TestMethod]
    [Timeout(60000)]
    public unsafe void SynchronousUpload_RecoversFromFailedGrowth()
    {
        using var context = CreateContext();
        var data = new byte[40 * MiB];
        new Random(1).NextBytes(data);
        using var buffer = CreateTarget(context, data);
        var downloaded = new byte[data.Length];
        fixed (byte* source = data, target = downloaded)
        {
            context.HostVisibleBufferLimit = 0;
            for (var i = 0; i < 2; ++i)
            {
                Assert.AreEqual(
                    ResultCode.OutOfMemory,
                    context.Upload(buffer.Handle, 0, (nint)source, (uint)data.Length)
                );
            }

            context.HostVisibleBufferLimit = ulong.MaxValue;
            context.Upload(buffer.Handle, 0, (nint)source, (uint)data.Length).CheckResult();
            context.Download(buffer.Handle, (nint)target, (uint)data.Length, 0).CheckResult();
        }
        Assert.IsTrue(data.AsSpan().SequenceEqual(downloaded));
    }

    [TestMethod]
    [Timeout(60000)]
    public unsafe void CreateBuffer_FailsWhenItsDataCannotBeUploaded()
    {
        using var context = CreateContext();
        var data = new byte[40 * MiB];
        fixed (byte* source = data)
        {
            var desc = new BufferDesc
            {
                DataSize = (uint)data.Length,
                Usage = BufferUsageBits.Storage,
                Data = (nint)source,
            };
            context.HostVisibleBufferLimit = 0;
            Assert.AreEqual(ResultCode.OutOfMemory, context.CreateBuffer(desc, out var failed, "Failed"));
            Assert.IsFalse(failed.Valid);
            var count = context.BuffersPool.Count;
            Assert.AreEqual(ResultCode.OutOfMemory, context.CreateBuffer(desc, out _, "Failed"));
            Assert.AreEqual(count, context.BuffersPool.Count, "The buffer leaks.");

            context.HostVisibleBufferLimit = ulong.MaxValue;
            context.CreateBuffer(desc, out var buffer, "Created").CheckResult();
            buffer.Dispose();
        }
    }

    private static BufferResource CreateTarget(VulkanContext context, byte[] data)
    {
        context
            .CreateBuffer(
                new BufferDesc { DataSize = (uint)data.Length, Usage = BufferUsageBits.Storage },
                out var buffer,
                "Upload target"
            )
            .CheckResult();
        return buffer;
    }

    private static void Upload(
        VulkanTransferQueue queue,
        BufferHandle buffer,
        byte[] data,
        uint size,
        ulong expectedStagingSize
    )
    {
        var upload = queue.EnqueueBufferUpload(buffer, 0, data, size);
        Assert.AreEqual(ResultCode.Ok, upload.Task.Result.Result);
        Assert.AreEqual(expectedStagingSize, queue.StagingBufferSize);
    }
}
