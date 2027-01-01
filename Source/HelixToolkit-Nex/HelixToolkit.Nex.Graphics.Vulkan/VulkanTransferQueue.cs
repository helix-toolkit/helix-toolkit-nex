using System.Buffers;
using System.Collections.Concurrent;
using System.Numerics;

namespace HelixToolkit.Nex.Graphics.Vulkan;

/// <summary>
/// Manages asynchronous GPU upload operations using a dedicated or shared transfer queue.
/// </summary>
/// <remarks>
/// <para>
/// This class provides a thread-safe mechanism for uploading buffer and texture data to the GPU
/// without blocking the main rendering thread. It uses a separate command pool and queue
/// (ideally a dedicated DMA transfer queue) to perform copy operations concurrently.
/// </para>
/// <para>
/// <b>Architecture:</b>
/// <list type="bullet">
/// <item>A background thread processes queued upload requests</item>
/// <item>Each upload copies data to a staging buffer, records a transfer command, and submits it</item>
/// <item>Each transfer signals a timeline semaphore. Submits to the graphics queue wait for the completed transfers
/// (<see cref="CompletedTransfers"/>), which makes the data visible to them. Buffers are shared between the queue
/// families, so they need no ownership transfer</item>
/// <item>Callers receive an <see cref="AsyncUploadHandle"/> to track completion</item>
/// </list>
/// </para>
/// </remarks>
internal sealed class VulkanTransferQueue : IDisposable
{
    private const int KMaxInflightTransfers = 16;
    private const uint KStagingAlignment = 16;
    private const uint KMinStagingBufferSize = 1024u * 1024u;
    private const uint KMaxStagingBufferSize = 64u * 1024u * 1024u;

    private static readonly ILogger _logger = LogManager.Create<VulkanTransferQueue>();

    private readonly VulkanContext _ctx;
    private readonly VkDeviceApi _deviceApi;
    private readonly VkQueue _transferQueue;
    private readonly VkCommandPool _commandPool;
    private readonly uint32_t _transferQueueFamilyIndex;

    // Signaled by each transfer with the next value
    private readonly VkSemaphore _semaphore;
    private ulong _submittedValue;
    private ulong _completedValue;

    /// <summary>
    /// Guards submits to the queue. This is <see cref="VulkanContext.GraphicsQueueLock"/> when uploads
    /// share the graphics queue, and a private lock when there is a dedicated transfer queue.
    /// </summary>
    private readonly object _queueSubmitLock;

    // Staging buffer for CPU→GPU copies. Created by the worker thread for the first buffer upload and
    // replaced when an upload needs a larger one.
    private readonly uint _maxStagingBufferSize;
    private BufferResource _stagingBuffer = BufferResource.Null;
    private uint32_t _stagingBufferOffset = 0;

    // Inflight transfer tracking
    private readonly TransferSlot[] _slots = new TransferSlot[KMaxInflightTransfers];
    private readonly object _lock = new();

    // Background upload queue
    private readonly BlockingCollection<UploadRequest> _uploadQueue = new(KMaxInflightTransfers);
    private readonly Thread _workerThread;
    private volatile bool _disposed;

    /// <summary>Whether <see cref="Dispose()"/> was called, even if it is still waiting.</summary>
    internal bool IsDisposed => _disposed;

    /// <summary>Size of the staging buffer, 0 before the first buffer upload.</summary>
    internal ulong StagingBufferSize => _ctx.BuffersPool.Get(_stagingBuffer.Handle)?.BufferSize ?? 0;

    /// <summary>The semaphore and its value for the last completed transfer, 0 if there is none.</summary>
    internal VkSemaphoreSubmitInfo CompletedTransfers =>
        new()
        {
            semaphore = _semaphore,
            value = Volatile.Read(ref _completedValue),
            stageMask = VkPipelineStageFlags2.AllCommands,
        };

    private struct TransferSlot
    {
        public VkCommandBuffer CommandBuffer;
        public VkFence Fence;
        public bool InUse;

        /// <summary>Whether the fence belongs to a submit and was not reset yet.</summary>
        public bool Submitted;
    }

    // Base request: uses a delegate to complete the typed AsyncUploadHandle<THandle>
    // without making the process methods themselves generic.
    private abstract class UploadRequest(Action<ResultCode> complete)
    {
        public void Complete(ResultCode result) => complete(result);

        public abstract MemoryHandle Pin();

        public abstract size_t DataSize { get; }
    }

    private abstract class BufferUploadRequest(
        Action<ResultCode> complete,
        BufferHandle destBuffer,
        uint offset
    ) : UploadRequest(complete)
    {
        public BufferHandle DestBuffer { get; } = destBuffer;
        public uint Offset { get; } = offset;
    }

    private sealed class BufferUploadRequest<T>(
        Action<ResultCode> complete,
        BufferHandle destBuffer,
        uint offset,
        T[] data,
        size_t count
    ) : BufferUploadRequest(complete, destBuffer, offset)
        where T : unmanaged
    {
        public T[] Data { get; } = data;
        public size_t Count { get; } = count;
        public override uint DataSize => Count * NativeHelper.SizeOf<T>();

        public override MemoryHandle Pin()
        {
            return Data.Pin();
        }
    }

    private abstract class TextureUploadRequest(
        Action<ResultCode> complete,
        TextureHandle destTexture,
        TextureRangeDesc range
    ) : UploadRequest(complete)
    {
        public TextureHandle DestTexture { get; } = destTexture;
        public TextureRangeDesc Range { get; } = range;
    }

    private sealed class TextureUploadRequest<T>(
        Action<ResultCode> complete,
        TextureHandle destTexture,
        TextureRangeDesc range,
        T[] data,
        size_t count
    ) : TextureUploadRequest(complete, destTexture, range)
        where T : unmanaged
    {
        public T[] Data { get; } = data;
        public size_t Count { get; } = count;
        public override uint DataSize => Count * NativeHelper.SizeOf<T>();

        public override MemoryHandle Pin()
        {
            return Data.Pin();
        }
    }

    public VulkanTransferQueue(VulkanContext ctx)
    {
        _ctx = ctx;
        _deviceApi = ctx.DeviceApi;

        // Use dedicated transfer queue if available, otherwise fall back to graphics queue
        if (ctx.DeviceQueues.HasDedicatedTransferQueue)
        {
            _transferQueueFamilyIndex = ctx.DeviceQueues.TransferQueueFamilyIndex;
            _transferQueue = ctx.DeviceQueues.TransferQueue;
            _queueSubmitLock = new();
            _logger.LogInformation(
                "Using dedicated transfer queue (family {INDEX})",
                _transferQueueFamilyIndex
            );
        }
        else
        {
            _transferQueueFamilyIndex = ctx.DeviceQueues.GraphicsQueueFamilyIndex;
            _transferQueue = ctx.DeviceQueues.GraphicsQueue;
            _queueSubmitLock = ctx.GraphicsQueueLock;
            _logger.LogInformation(
                "Using graphics queue for async transfers (no dedicated transfer queue)"
            );
        }

        _semaphore = ctx.CreateSemaphoreTimeline(0, "Semaphore: async transfers");

        // Create command pool for the transfer queue family
        unsafe
        {
            VkCommandPoolCreateInfo ci = new()
            {
                flags =
                    VK.VK_COMMAND_POOL_CREATE_RESET_COMMAND_BUFFER_BIT
                    | VK.VK_COMMAND_POOL_CREATE_TRANSIENT_BIT,
                queueFamilyIndex = _transferQueueFamilyIndex,
            };
            _deviceApi.vkCreateCommandPool(ci, null, out _commandPool).CheckResult();

            if (GraphicsSettings.EnableDebug)
            {
                _ctx.SetDebugObjectName(
                    VK.VK_OBJECT_TYPE_COMMAND_POOL,
                    (nuint)_commandPool.Handle,
                    "[Vk.TransferCmdPool]: async uploads"
                );
            }

            // Allocate command buffers and fences for inflight transfers
            for (int i = 0; i < KMaxInflightTransfers; i++)
            {
                VkCommandBufferAllocateInfo ai = new()
                {
                    commandPool = _commandPool,
                    level = VK.VK_COMMAND_BUFFER_LEVEL_PRIMARY,
                    commandBufferCount = 1,
                };
                VkCommandBuffer cmdBuf = VkCommandBuffer.Null;
                _deviceApi.vkAllocateCommandBuffers(&ai, &cmdBuf).CheckResult();

                _slots[i] = new TransferSlot
                {
                    CommandBuffer = cmdBuf,
                    Fence = _ctx.CreateFence($"Fence: transfer slot {i}"),
                    InUse = false,
                };
            }
        }

        ref readonly var limits = ref _ctx.GetVkPhysicalDeviceProperties().limits;
        _maxStagingBufferSize = Math.Min(KMaxStagingBufferSize, limits.maxStorageBufferRange);

        // Start worker thread
        _workerThread = new Thread(WorkerLoop)
        {
            Name = "VulkanTransferQueue",
            IsBackground = true,
            Priority = GraphicsSettings.UploadThreadPriority,
        };
        _workerThread.Start();
    }

    /// <summary>
    /// Enqueues an asynchronous buffer upload.
    /// The data is read later, so it must not change until the upload is complete.
    /// </summary>
    public AsyncUploadHandle<BufferHandle> EnqueueBufferUpload<T>(
        in BufferHandle destBuffer,
        uint offset,
        T[] data,
        size_t count
    )
        where T : unmanaged
    {
        if (count == 0)
            return AsyncUploadHandle<BufferHandle>.CreateCompleted(ResultCode.Ok, destBuffer);
        if (data.Length < count)
            throw new ArgumentException("Data array length is less than count", nameof(data));
        var uploadHandle = new AsyncUploadHandle<BufferHandle>();
        var captured = destBuffer; // capture for closure
        Enqueue(
            new BufferUploadRequest<T>(
                result => uploadHandle.Complete(result, captured),
                destBuffer,
                offset,
                data,
                count
            )
        );
        return uploadHandle;
    }

    /// <summary>
    /// Enqueues an asynchronous texture upload.
    /// The data is read later, so it must not change until the upload is complete.
    /// </summary>
    public AsyncUploadHandle<TextureHandle> EnqueueTextureUpload<T>(
        in TextureHandle destTexture,
        in TextureRangeDesc range,
        T[] data,
        size_t count
    )
        where T : unmanaged
    {
        if (data.Length < count)
            throw new ArgumentException("Data array length is less than count", nameof(data));
        if (count == 0)
            return AsyncUploadHandle<TextureHandle>.CreateCompleted(ResultCode.Ok, destTexture);
        var uploadHandle = new AsyncUploadHandle<TextureHandle>();
        var captured = destTexture; // capture for closure
        Enqueue(
            new TextureUploadRequest<T>(
                result => uploadHandle.Complete(result, captured),
                destTexture,
                range,
                data,
                count
            )
        );
        return uploadHandle;
    }

    private void Enqueue(UploadRequest request)
    {
        try
        {
            _uploadQueue.Add(request);
        }
        catch (InvalidOperationException)
        {
            // The queue was closed by Dispose, possibly while this call waited for free space
            request.Complete(ResultCode.InvalidState);
        }
    }

    /// <summary>
    /// Waits for all pending uploads to complete. Call during frame boundaries or shutdown.
    /// </summary>
    public void WaitAll()
    {
        lock (_lock)
        {
            unsafe
            {
                for (int i = 0; i < KMaxInflightTransfers; i++)
                {
                    if (_slots[i].Submitted)
                    {
                        var fence = _slots[i].Fence;
                        VulkanWait.ForFences(_deviceApi, 1, &fence);
                        _deviceApi.vkResetFences(1, &fence);
                        _deviceApi.vkResetCommandBuffer(
                            _slots[i].CommandBuffer,
                            new VkCommandBufferResetFlags()
                        );
                        _slots[i].InUse = false;
                        _slots[i].Submitted = false;
                    }
                }
            }
        }
    }

    /// <summary>
    /// Waits for the submitted transfers and runs the action before another one can be submitted.
    /// </summary>
    public void RunWhileIdle(Action action)
    {
        lock (_lock)
        {
            unsafe
            {
                for (int i = 0; i < KMaxInflightTransfers; i++)
                {
                    if (_slots[i].Submitted)
                    {
                        // The worker resets the fence, it may be waiting for it as well
                        var fence = _slots[i].Fence;
                        VulkanWait.ForFences(_deviceApi, 1, &fence);
                    }
                }
            }
            action();
        }
    }

    private void WorkerLoop()
    {
        try
        {
            foreach (var request in _uploadQueue.GetConsumingEnumerable())
            {
                if (_disposed)
                {
                    // Complete the requests still queued, somebody may be awaiting them
                    request.Complete(ResultCode.InvalidState);
                    continue;
                }

                try
                {
                    ProcessRequest(request);
                    Thread.Yield(); // Yield to allow other work on this thread if uploads are frequent
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error processing async upload request");
                    request.Complete(ResultCode.RuntimeError);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown
        }
    }

    private void ProcessRequest(UploadRequest request)
    {
        _logger.LogDebug("Processing async upload request of type {TYPE}", request.GetType().Name);
        switch (request)
        {
            case BufferUploadRequest req:
                ProcessBufferUpload(req);
                break;
            case TextureUploadRequest req:
                ProcessTextureUpload(req);
                break;
        }
    }

    private void ProcessBufferUpload(BufferUploadRequest request)
    {
        var destBuffer = _ctx.BuffersPool.Get(request.DestBuffer);
        if (destBuffer is null)
        {
            request.Complete(ResultCode.InvalidState);
            return;
        }
        if ((ulong)request.Offset + request.DataSize > destBuffer.BufferSize)
        {
            _logger.LogError(
                "Async buffer upload out of range: offset {OFFSET}, size {SIZE}, buffer size {BUFFER_SIZE}",
                request.Offset,
                request.DataSize,
                destBuffer.BufferSize
            );
            request.Complete(ResultCode.ArgumentOutOfRange);
            return;
        }
        // Before the transfer begins: the GPU does not use the destination if this times out
        var stagingResult = EnsureStagingBuffer(request.DataSize, out var stagingBuf);
        if (stagingBuf is null)
        {
            request.Complete(stagingResult);
            return;
        }
        if (!destBuffer.TryBeginTransfer())
        {
            request.Complete(ResultCode.InvalidState);
            return;
        }
        var completed = true;
        ResultCode result;
        try
        {
            result = TransferToBuffer(request, stagingBuf, destBuffer);
        }
        catch (GpuWaitTimeoutException)
        {
            // The GPU may still write to the buffer, so it is never freed
            completed = false;
            throw;
        }
        finally
        {
            if (completed)
            {
                destBuffer.EndTransfer();
            }
        }
        request.Complete(result);
    }

    private ResultCode TransferToBuffer(
        BufferUploadRequest request,
        VulkanBuffer stagingBuf,
        VulkanBuffer destBuffer
    )
    {
        var dstVersion = destBuffer.DirtyVersion;

        // Data larger than the staging buffer is transferred in several steps
        var capacity = (uint)stagingBuf.BufferSize;
        unsafe
        {
            using var src = request.Pin();
            for (uint done = 0; done < request.DataSize;)
            {
                if (_disposed)
                {
                    return ResultCode.InvalidState;
                }
                var chunkSize = Math.Min(request.DataSize - done, capacity);
                CopyToBuffer(
                    stagingBuf,
                    capacity,
                    destBuffer,
                    request.Offset + done,
                    (nint)((byte*)src.Pointer + done),
                    chunkSize
                );
                done += chunkSize;
            }
        }
        destBuffer.TryClearDirty(dstVersion);
        return ResultCode.Ok;
    }

    /// <summary>
    /// Copies data that fits the staging buffer to the destination and waits for the transfer.
    /// </summary>
    private void CopyToBuffer(
        VulkanBuffer stagingBuf,
        uint capacity,
        VulkanBuffer destBuffer,
        uint destOffset,
        nint data,
        uint dataSize
    )
    {
        // Reserve staging space before acquiring a slot: WaitAllSlots would otherwise wait for the fence
        // of the slot acquired here, which nothing has submitted yet.
        uint stagingOffset;
        lock (_lock)
        {
            if (_stagingBufferOffset + dataSize > capacity)
            {
                // Reset staging offset - wait for all inflight transfers first
                WaitAllSlots();
                _stagingBufferOffset = 0;
            }
            stagingOffset = _stagingBufferOffset;
            _stagingBufferOffset += Alignment.GetAlignedSize(dataSize, KStagingAlignment);
        }

        stagingBuf.BufferSubData(stagingOffset, dataSize, data);

        ref var slot = ref _slots[AcquireSlot()];
        ulong transfer;
        try
        {
            transfer = RecordAndSubmitCopy(ref slot, stagingBuf, stagingOffset, destBuffer, destOffset, dataSize);
        }
        catch
        {
            // Nothing was submitted, so the fence will never be signaled
            lock (_lock)
            {
                slot.InUse = false;
            }
            throw;
        }

        // Wait for this specific transfer and signal completion
        unsafe
        {
            var fence = slot.Fence;
            VulkanWait.ForFences(_deviceApi, 1, &fence);
            // Before the upload is reported as completed. Only the worker thread writes it, in ascending order
            Volatile.Write(ref _completedValue, transfer);
            // Inside the lock, RunWhileIdle may be waiting for the same fence
            lock (_lock)
            {
                _deviceApi.vkResetFences(1, &fence);
                _deviceApi.vkResetCommandBuffer(slot.CommandBuffer, new VkCommandBufferResetFlags());
                slot.Submitted = false;
                slot.InUse = false;
            }
        }
    }

    /// <returns>The value that <see cref="_semaphore"/> has once the copy has completed.</returns>
    private ulong RecordAndSubmitCopy(
        ref TransferSlot slot,
        VulkanBuffer stagingBuf,
        uint stagingOffset,
        VulkanBuffer destBuffer,
        uint destOffset,
        uint dataSize
    )
    {
        unsafe
        {
            VkCommandBufferBeginInfo bi = new()
            {
                flags = VK.VK_COMMAND_BUFFER_USAGE_ONE_TIME_SUBMIT_BIT,
            };
            _deviceApi.vkBeginCommandBuffer(slot.CommandBuffer, &bi).CheckResult();

            VkBufferCopy copy = new()
            {
                srcOffset = stagingOffset,
                dstOffset = destOffset,
                size = dataSize,
            };
            _deviceApi.vkCmdCopyBuffer(
                slot.CommandBuffer,
                stagingBuf.VkBuffer,
                destBuffer.VkBuffer,
                1,
                &copy
            );

            // For later work on the same queue. The semaphore is for the other one.
            VkBufferMemoryBarrier2 barrier = new()
            {
                srcStageMask = VkPipelineStageFlags2.Transfer,
                srcAccessMask = VkAccessFlags2.TransferWrite,
                dstStageMask = VkPipelineStageFlags2.AllCommands,
                dstAccessMask = VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite,
                srcQueueFamilyIndex = VK.VK_QUEUE_FAMILY_IGNORED,
                dstQueueFamilyIndex = VK.VK_QUEUE_FAMILY_IGNORED,
                buffer = destBuffer.VkBuffer,
                offset = destOffset,
                size = dataSize,
            };
            VkDependencyInfo depInfo = new()
            {
                bufferMemoryBarrierCount = 1,
                pBufferMemoryBarriers = &barrier,
            };
            _deviceApi.vkCmdPipelineBarrier2(slot.CommandBuffer, &depInfo);

            _deviceApi.vkEndCommandBuffer(slot.CommandBuffer).CheckResult();

            // Submit
            VkCommandBufferSubmitInfo bufferSI = new() { commandBuffer = slot.CommandBuffer };
            VkSemaphoreSubmitInfo signal = new()
            {
                semaphore = _semaphore,
                stageMask = VkPipelineStageFlags2.AllCommands,
            };
            VkSubmitInfo2 si = new()
            {
                commandBufferInfoCount = 1,
                pCommandBufferInfos = &bufferSI,
                signalSemaphoreInfoCount = 1,
                pSignalSemaphoreInfos = &signal,
            };

            lock (_lock)
            {
                signal.value = ++_submittedValue;
                lock (_queueSubmitLock)
                {
                    _deviceApi.vkQueueSubmit2(_transferQueue, 1, &si, slot.Fence).CheckResult();
                }
                slot.Submitted = true;
            }
            return signal.value;
        }
    }

    private void ProcessTextureUpload(TextureUploadRequest request)
    {
        var destImage = _ctx.TexturesPool.Get(request.DestTexture);
        if (destImage is null || !destImage.TryBeginTransfer())
        {
            request.Complete(ResultCode.InvalidState);
            return;
        }

        // For texture uploads, delegate to the staging device on the graphics queue
        // since texture layout transitions and mipmap handling are complex.
        // The async benefit here is that we run it on a background thread.
        ResultCode result;
        try
        {
            unsafe
            {
                using var src = request.Pin();
                result = _ctx.Upload(
                    request.DestTexture,
                    request.Range,
                    (nint)src.Pointer,
                    request.DataSize
                );
            }
        }
        finally
        {
            // Copies already submitted are waited for before the image is destroyed
            destImage.EndTransfer();
        }

        request.Complete(result);
    }

    private int AcquireSlot()
    {
        while (true)
        {
            lock (_lock)
            {
                for (int i = 0; i < KMaxInflightTransfers; i++)
                {
                    if (!_slots[i].InUse)
                    {
                        _slots[i].InUse = true;
                        return i;
                    }

                    // Check if a slot's fence is signaled
                    unsafe
                    {
                        var fence = _slots[i].Fence;
                        if (
                            _slots[i].Submitted
                            && _deviceApi.vkGetFenceStatus(fence) == VkResult.Success
                        )
                        {
                            _slots[i].Submitted = false;
                            _deviceApi.vkResetFences(1, &fence);
                            _deviceApi.vkResetCommandBuffer(
                                _slots[i].CommandBuffer,
                                new VkCommandBufferResetFlags()
                            );
                            _slots[i].InUse = true;
                            return i;
                        }
                    }
                }
            }

            ObjectDisposedException.ThrowIf(_disposed, this);

            // All slots in use, wait briefly
            Thread.Sleep(1);
        }
    }

    private void WaitAllSlots()
    {
        unsafe
        {
            for (int i = 0; i < KMaxInflightTransfers; i++)
            {
                if (_slots[i].Submitted)
                {
                    var fence = _slots[i].Fence;
                    VulkanWait.ForFences(_deviceApi, 1, &fence);
                    _deviceApi.vkResetFences(1, &fence);
                    _deviceApi.vkResetCommandBuffer(
                        _slots[i].CommandBuffer,
                        new VkCommandBufferResetFlags()
                    );
                    _slots[i].InUse = false;
                    _slots[i].Submitted = false;
                }
            }
        }
    }

    /// <summary>
    /// Gets a staging buffer for the data. It is smaller than the data if that exceeds the maximum size
    /// or memory is short. Only for the worker thread.
    /// </summary>
    private ResultCode EnsureStagingBuffer(uint dataSize, out VulkanBuffer? stagingBuf)
    {
        var bufferSize = Math.Clamp(
            BitOperations.RoundUpToPowerOf2(Math.Min(dataSize, _maxStagingBufferSize)),
            Math.Min(KMinStagingBufferSize, _maxStagingBufferSize),
            _maxStagingBufferSize
        );
        stagingBuf = _ctx.BuffersPool.Get(_stagingBuffer.Handle);
        if (stagingBuf is not null)
        {
            if (stagingBuf.BufferSize >= bufferSize)
            {
                return ResultCode.Ok;
            }
            // If this times out, the GPU may still read the buffer and it is kept
            lock (_lock)
            {
                WaitAllSlots();
            }
            // Only the transfers just waited for used it, so there is no need to wait for other submits
            stagingBuf.DisposeImmediately();
            stagingBuf = null;
            _stagingBuffer.Dispose();
            _stagingBuffer = BufferResource.Null;
        }
        _stagingBufferOffset = 0;

        while (true)
        {
            var ret = _ctx.CreateBuffer(
                bufferSize,
                VK.VK_BUFFER_USAGE_TRANSFER_SRC_BIT,
                VK.VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT | VK.VK_MEMORY_PROPERTY_HOST_COHERENT_BIT,
                out var bufHandle,
                "Buffer: async transfer staging"
            );
            if (ret == ResultCode.Ok)
            {
                _stagingBuffer = new BufferResource(_ctx, bufHandle);
                stagingBuf = _ctx.BuffersPool.Get(bufHandle);
                return ResultCode.Ok;
            }
            if (bufferSize <= KMinStagingBufferSize)
            {
                // The next upload tries again
                _logger.LogError("Failed to create async staging buffer: {ERROR}", ret);
                return ret;
            }
            _logger.LogWarning(
                "Failed to create async staging buffer of {SIZE} bytes, trying a smaller one: {ERROR}",
                bufferSize,
                ret
            );
            bufferSize = Math.Max(bufferSize / 2, KMinStagingBufferSize);
        }
    }

    #region Dispose
    private bool _disposedValue;

    private void Dispose(bool disposing)
    {
        if (!_disposedValue)
        {
            _disposed = true;
            _uploadQueue.CompleteAdding();

            if (disposing)
            {
                // Wait for worker thread to finish
                // The current upload may wait for the GPU as long as GpuWaitTimeout
                var gpuTimeout = GraphicsSettings.GpuWaitTimeout;
                var workerExited = _workerThread.Join(
                    gpuTimeout == Timeout.InfiniteTimeSpan
                        ? gpuTimeout
                        : gpuTimeout + TimeSpan.FromSeconds(5)
                );
                if (!workerExited)
                {
                    _logger.LogError("The async upload thread did not stop in time.");
                }
                while (_uploadQueue.TryTake(out var request))
                {
                    request.Complete(ResultCode.InvalidState);
                }

                if (!workerExited)
                {
                    // It still uses the fences and command buffers, so they are leaked
                    _disposedValue = true;
                    throw new GpuWaitTimeoutException("The async upload thread did not stop in time.");
                }

                WaitAll();

                unsafe
                {
                    for (int i = 0; i < KMaxInflightTransfers; i++)
                    {
                        var cmdBuf = _slots[i].CommandBuffer;
                        _deviceApi.vkFreeCommandBuffers(_commandPool, 1, &cmdBuf);
                        _deviceApi.vkDestroyFence(_slots[i].Fence, null);
                    }

                    _deviceApi.vkDestroyCommandPool(_commandPool, null);
                }
                // Submits to the graphics queue that wait for it may not have completed
                _ctx.DeferredTask(() =>
                {
                    unsafe
                    {
                        _deviceApi.vkDestroySemaphore(_semaphore, null);
                    }
                });

                _stagingBuffer.Dispose();
                _stagingBuffer = BufferResource.Null;
                _uploadQueue.Dispose();
            }

            _disposedValue = true;
        }
    }

    public void Dispose()
    {
        Dispose(disposing: true);
    }
    #endregion
}
