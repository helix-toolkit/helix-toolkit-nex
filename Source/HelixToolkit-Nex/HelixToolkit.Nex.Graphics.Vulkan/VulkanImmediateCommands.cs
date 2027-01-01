namespace HelixToolkit.Nex.Graphics.Vulkan;

/// <summary>
/// Manages a pool of Vulkan command buffers for immediate submission.
/// Uses a free-list pool design: any available buffer can be acquired,
/// and buffers are returned to the pool after their fence signals.
///
/// Buffer states:
///   Available  — IsAvailable=true (CmdBuffer==Null). Ready to be acquired.
///   Encoding   — IsEncoding=true. Being recorded into. Not yet submitted.
///   InFlight   — !IsAvailable && !IsEncoding. Submitted to GPU, fence pending.
///
/// Invariants:
///   - A buffer is only reset (vkResetCommandBuffer + vkResetFences) after its fence signals.
///   - Wait(handle) only resets the buffer if handle.SubmitId matches the buffer's current SubmitId.
///   - The in-flight queue holds only submitted buffers that are not recycled yet.
///   - No external counter tracks availability — IsAvailable is the single source of truth.
/// </summary>
internal sealed class VulkanImmediateCommands : IDisposable
{
    /// <summary>Default primary command-buffer pool size (the render/frame instance).</summary>
    private const uint32_t KMaxCommandBuffers = 32;

    /// <summary>
    /// Smaller pool size for the upload instance. Staging uploads are effectively serialized
    /// (each holds <see cref="SubmitLock"/> for a full Acquire→record→Submit), so a handful of
    /// buffers is enough to keep a few transfers in flight without the 32-buffer footprint.
    /// </summary>
    internal const uint32_t KUploadCommandBuffers = 8;

    private const uint32_t KMaxSecondaryCommandBuffers = 64;
    private static readonly ILogger _logger = LogManager.Create<VulkanImmediateCommands>();

    private readonly VulkanContext _context;
    private readonly VkDeviceApi _deviceApi;
    private readonly VkQueue _queue = VkQueue.Null;
    private readonly VkCommandPool _commandPool = VkCommandPool.Null;
    private readonly VkCommandPool _secondaryCommandPool = VkCommandPool.Null;
    private readonly uint32_t _queueFamilyIndex = 0;
    private readonly bool _hasExtDeviceFault = false;

    // Number of primary command buffers this instance preallocates (see the constructor).
    private readonly uint32_t _maxCommandBuffers;

    private readonly CommandBuffer[] _buffers;

    // Secondary command buffer pool
    private readonly List<CommandBuffer> _secondaryBuffers = new();
    private readonly object _secondaryBuffersLock = new();

    /// <summary>
    /// Serializes all use of THIS instance's command pool and its per-instance submission state
    /// (free/in-flight lists, semaphore chain, submit counter).
    /// <para>
    /// The Vulkan spec requires the owning <see cref="VkCommandPool"/> to be externally
    /// synchronized: two threads must not record into buffers from the same pool concurrently. A
    /// single instance may legitimately be driven from more than one thread — the upload instance
    /// used by <see cref="VulkanStagingDevice"/> is exercised by both the render thread (mipmap
    /// generation / read-back) and background upload threads (e.g. glTF import runs its
    /// geometry/texture uploads on a thread-pool task). This reentrant monitor is entered in
    /// <see cref="Acquire"/> and released in <see cref="Submit(CommandBuffer, void*)"/>, making the
    /// whole Acquire→record→Submit span exclusive; callers MUST pair every <see cref="Acquire"/>
    /// with exactly one <c>Submit</c> on the same thread. The staging device additionally holds this
    /// lock across each complete operation so its region bookkeeping is protected. Query/wait
    /// helpers take it briefly.
    /// </para>
    /// <para>
    /// Render frames and background uploads use SEPARATE instances (separate pools + semaphore
    /// chains), so this per-instance lock never couples a blocking frame (swapchain acquire /
    /// present) with an upload. The one resource the two instances share — the <see cref="VkQueue"/>,
    /// which also requires external synchronization for <c>vkQueueSubmit</c> — is guarded by the
    /// cross-instance <see cref="_queueSubmitLock"/> held only around the submit call itself.
    /// </para>
    /// </summary>
    internal object SubmitLock { get; } = new();

    /// <summary>
    /// Cross-instance lock guarding <c>vkQueueSubmit2</c> on the shared <see cref="VkQueue"/>. All
    /// <see cref="VulkanImmediateCommands"/> instances that target the same queue are constructed
    /// with the same lock object so their submits never overlap on the queue (Vulkan external
    /// synchronization). Held only around the submit call — never across recording or a fence wait —
    /// so it cannot deadlock.
    /// </summary>
    private readonly object _queueSubmitLock;

    // Semaphore state for the next submit
    private SubmitHandle _lastSubmitHandle = SubmitHandle.Null;
    private SubmitHandle _nextSubmitHandle = SubmitHandle.Null;
    private VkSemaphoreSubmitInfo _lastSubmitSemaphore = new()
    {
        stageMask = VkPipelineStageFlags2.AllCommands,
    };
    private VkSemaphoreSubmitInfo _waitSemaphore = new()
    {
        stageMask = VkPipelineStageFlags2.AllCommands,
    };
    private VkSemaphoreSubmitInfo _signalSemaphore = new()
    {
        stageMask = VkPipelineStageFlags2.AllCommands,
    };
    private VkSemaphoreSubmitInfo _presentSignalSemaphore = new()
    {
        stageMask = VkPipelineStageFlags2.AllCommands,
    };
    private uint16_t _submitCounter = 1;

    /// <summary>The last of <see cref="VulkanContext.CompletedTransfers"/> that a submit has waited for.</summary>
    internal ulong LastWaitedTransfer { get; private set; }

    /// <param name="queueSubmitLock">
    /// Lock shared by every instance targeting the same <see cref="VkQueue"/>, guarding
    /// <c>vkQueueSubmit2</c> (see <see cref="_queueSubmitLock"/>). Pass <see langword="null"/> to use
    /// a private lock when this instance owns its queue exclusively.
    /// </param>
    /// <param name="maxCommandBuffers">
    /// Number of primary command buffers to preallocate. Defaults to <see cref="KMaxCommandBuffers"/>
    /// for the render/frame instance; the upload instance passes the smaller
    /// <see cref="KUploadCommandBuffers"/> to keep its footprint low.
    /// </param>
    public VulkanImmediateCommands(
        VulkanContext context,
        uint32_t queueFamilyIndex,
        bool hasEXTDeviceFault,
        object? queueSubmitLock = null,
        uint32_t maxCommandBuffers = KMaxCommandBuffers
    )
    {
        _context = context;
        _deviceApi = context.DeviceApi;
        _queueFamilyIndex = queueFamilyIndex;
        _hasExtDeviceFault = hasEXTDeviceFault;
        _queueSubmitLock = queueSubmitLock ?? new object();
        _maxCommandBuffers = Math.Max(1u, maxCommandBuffers);
        _buffers = new CommandBuffer[_maxCommandBuffers];

        _deviceApi.vkGetDeviceQueue(queueFamilyIndex, 0, out _queue);

        VkCommandPoolCreateInfo ci = new()
        {
            flags =
                VK.VK_COMMAND_POOL_CREATE_RESET_COMMAND_BUFFER_BIT
                | VK.VK_COMMAND_POOL_CREATE_TRANSIENT_BIT,
            queueFamilyIndex = queueFamilyIndex,
        };
        unsafe
        {
            _deviceApi.vkCreateCommandPool(ci, null, out _commandPool).CheckResult();
        }

        ci.flags = VK.VK_COMMAND_POOL_CREATE_RESET_COMMAND_BUFFER_BIT;
        unsafe
        {
            _deviceApi.vkCreateCommandPool(ci, null, out _secondaryCommandPool).CheckResult();
        }

        if (GraphicsSettings.EnableDebug)
        {
            _context.SetDebugObjectName(
                VK.VK_OBJECT_TYPE_COMMAND_POOL,
                (nuint)_commandPool.Handle,
                "ImmediateCmdPool"
            );
            _context.SetDebugObjectName(
                VK.VK_OBJECT_TYPE_COMMAND_POOL,
                (nuint)_secondaryCommandPool.Handle,
                "SecondaryCmdPool"
            );
        }

        for (uint32_t i = 0; i < _maxCommandBuffers; ++i)
        {
            _buffers[i] = new CommandBuffer(context, false, i, in _commandPool, queueFamilyIndex);
            _freeStack.Push(i);
        }
    }

    #region Primary Command Buffers - Acquire / Submit / Wait

    /// <summary>
    /// Stack of available buffer indices. Pop to acquire, push to return.
    /// </summary>
    private readonly Stack<uint32_t> _freeStack = new((int)KMaxCommandBuffers);

    /// <summary>
    /// Queue of in-flight buffer indices, ordered by submission time (oldest at front).
    /// Used for efficient fence polling — only need to check the front.
    /// </summary>
    private readonly Queue<uint32_t> _inFlightQueue = new((int)KMaxCommandBuffers);

    /// <summary>
    /// Acquires an available command buffer. O(1) when buffers are available.
    /// If none free, recycles completed buffers from the in-flight queue (front-to-back).
    /// If all still in-flight, stalls on the oldest buffer's fence.
    /// </summary>
    public CommandBuffer Acquire()
    {
        // Enter the pool/queue lock here and release it in Submit, so the whole
        // Acquire→record→Submit span is exclusive across threads (see SubmitLock). The lock is a
        // reentrant monitor, so a mid-frame acquire on the same thread (e.g. mipmap generation) is
        // safe; it is released only when the matching Submit unwinds the outermost acquire.
        Monitor.Enter(SubmitLock);
        try
        {
            // Fast path: pop from free stack
            if (_freeStack.Count > 0)
            {
                return BeginBuffer(_buffers[_freeStack.Pop()]);
            }

            // No free buffers — try to recycle completed ones from the front of the in-flight queue
            TryRecycleCompleted();

            if (_freeStack.Count > 0)
            {
                return BeginBuffer(_buffers[_freeStack.Pop()]);
            }

            // Still nothing — must stall on the oldest in-flight buffer
            _logger.LogWarning("All command buffers in-flight, stalling...");
            WaitAndRecycleFront();

            return BeginBuffer(_buffers[_freeStack.Pop()]);
        }
        catch
        {
            // Acquire failed before returning a buffer, so no Submit will follow to release the
            // lock — release the entry we just took to avoid leaking it.
            Monitor.Exit(SubmitLock);
            throw;
        }
    }

    private CommandBuffer BeginBuffer(CommandBuffer buf)
    {
        buf.Handle.SubmitId = _submitCounter;
        buf.BeginEncoding();
        _nextSubmitHandle = buf.Handle;
        return buf;
    }

    /// <summary>
    /// Non-blocking: checks fences at the front of the in-flight queue and recycles
    /// completed buffers back to the free stack. Stops at the first non-signaled fence
    /// (single-queue FIFO guarantee: if buffer N isn't done, N+1 can't be either).
    /// </summary>
    private void TryRecycleCompleted()
    {
        unsafe
        {
            while (_inFlightQueue.Count > 0)
            {
                var idx = _inFlightQueue.Peek();
                var buf = _buffers[idx];

                var fence = buf.Fence;
                if (_deviceApi.vkWaitForFences(1, &fence, VkBool32.True, 0) == VkResult.Success)
                {
                    _inFlightQueue.Dequeue();
                    buf.Reset();
                    _freeStack.Push(idx);
                }
                else
                {
                    // Oldest isn't done — nothing behind it can be either
                    break;
                }
            }
        }
    }

    /// <summary>
    /// Blocking: waits on the oldest in-flight buffer's fence, then recycles it.
    /// </summary>
    private void WaitAndRecycleFront()
    {
        HxDebug.Assert(_inFlightQueue.Count > 0, "No in-flight buffers to wait on");

        var idx = _inFlightQueue.Peek();
        var buf = _buffers[idx];

        unsafe
        {
            var fence = buf.Fence;
            // Stays in flight when this throws
            VulkanWait.ForFences(_deviceApi, 1, &fence);
        }
        _inFlightQueue.Dequeue();
        buf.Reset();
        _freeStack.Push(idx);
    }

    public SubmitHandle Submit(CommandBuffer cmdBuf)
    {
        unsafe
        {
            return Submit(cmdBuf, null);
        }
    }

    public unsafe SubmitHandle Submit(CommandBuffer cmdBuf, void* submitInfoPNext = null)
    {
        // Releases the SubmitLock entered by the matching Acquire (see SubmitLock). Wrapped in
        // try/finally so a submit-time failure (e.g. a device-lost thrown by CheckResult) still
        // releases the lock instead of deadlocking every subsequent Acquire.
        bool submitted = false;
        try
        {
            HxDebug.Assert(cmdBuf.IsEncoding);
            cmdBuf.EndEncoding();
            unsafe
            {
                var waitSemaphores = stackalloc VkSemaphoreSubmitInfo[3];
                uint32_t numWaitSemaphores = 0;
                if (_waitSemaphore.semaphore != VkSemaphore.Null)
                {
                    waitSemaphores[numWaitSemaphores++] = _waitSemaphore;
                }
                if (_lastSubmitSemaphore.semaphore != VkSemaphore.Null)
                {
                    waitSemaphores[numWaitSemaphores++] = _lastSubmitSemaphore;
                }
                var transfers = _context.CompletedTransfers;
                var waitForTransfers = transfers.value > LastWaitedTransfer;
                if (waitForTransfers)
                {
                    waitSemaphores[numWaitSemaphores++] = transfers;
                }

                var signalSemaphores = stackalloc VkSemaphoreSubmitInfo[3];
                signalSemaphores[0] = new VkSemaphoreSubmitInfo()
                {
                    semaphore = cmdBuf.Semaphore,
                    stageMask = VkPipelineStageFlags2.AllCommands,
                };

                uint32_t numSignalSemaphores = 1;
                if (_signalSemaphore.semaphore != VkSemaphore.Null)
                {
                    signalSemaphores[numSignalSemaphores++] = _signalSemaphore;
                }
                if (_presentSignalSemaphore.semaphore != VkSemaphore.Null)
                {
                    signalSemaphores[numSignalSemaphores++] = _presentSignalSemaphore;
                }

                VkCommandBufferSubmitInfo bufferSI = new() { commandBuffer = cmdBuf.CmdBuffer };
                VkSubmitInfo2 si = new()
                {
                    waitSemaphoreInfoCount = numWaitSemaphores,
                    pWaitSemaphoreInfos = waitSemaphores,
                    commandBufferInfoCount = 1u,
                    pCommandBufferInfos = &bufferSI,
                    signalSemaphoreInfoCount = numSignalSemaphores,
                    pSignalSemaphoreInfos = signalSemaphores,
                    pNext = submitInfoPNext,
                };
                // The VkQueue is shared with other immediate-command instances (e.g. the upload
                // instance when no dedicated transfer queue exists); serialize the submit across them.
                VkResult result;
                lock (_queueSubmitLock)
                {
                    result = _deviceApi.vkQueueSubmit2(_queue, 1u, &si, cmdBuf.Fence);
                }

                // A successful submit has handed the command buffer to the queue. A device-loss
                // result is also treated as submitted: the driver may have consumed the buffer even
                // though the queue cannot make progress, so it must not be reset and reused.
                if (result == VkResult.Success || result == VkResult.ErrorDeviceLost)
                {
                    submitted = true;
                }

                if (_hasExtDeviceFault && result == VkResult.ErrorDeviceLost)
                {
                    ReportDeviceFault();
                }

                ThrowIfSubmitFailed(result);

                if (waitForTransfers)
                {
                    LastWaitedTransfer = transfers.value;
                }
                _lastSubmitSemaphore.semaphore = cmdBuf.Semaphore;
                _lastSubmitHandle = cmdBuf.Handle;
                ClearOneShotSemaphores(
                    ref _waitSemaphore,
                    ref _signalSemaphore,
                    ref _presentSignalSemaphore
                );

                cmdBuf.CommitImageLayouts();
                _inFlightQueue.Enqueue(cmdBuf.Handle.BufferIndex);

                _submitCounter++;
                if (_submitCounter == 0)
                {
                    _submitCounter++;
                }

                return _lastSubmitHandle;
            }
        }
        catch
        {
            ClearOneShotSemaphores(
                ref _waitSemaphore,
                ref _signalSemaphore,
                ref _presentSignalSemaphore
            );
            if (!submitted)
            {
                RecycleFailedSubmit(cmdBuf);
            }
            else
            {
                cmdBuf.CommitImageLayouts();
            }
            throw;
        }
        finally
        {
            Monitor.Exit(SubmitLock);
        }
    }

    /// <summary>
    /// Submits a command buffer through the legacy <c>vkQueueSubmit</c> entry point.
    /// <c>VK_KHR_win32_keyed_mutex</c> specifies <c>VkWin32KeyedMutexAcquireReleaseInfoKHR</c> only
    /// for the <c>VkSubmitInfo</c> <c>pNext</c> chain (not <c>VkSubmitInfo2</c>), so keyed-mutex
    /// submissions use this variant across all drivers.
    /// </summary>
    public unsafe SubmitHandle SubmitV1(CommandBuffer cmdBuf, void* submitInfoPNext = null)
    {
        bool submitted = false;
        try
        {
            HxDebug.Assert(cmdBuf.IsEncoding);
            cmdBuf.EndEncoding();

            var waitSemaphores = stackalloc VkSemaphore[3];
            uint numWaitSemaphores = 0;
            if (_waitSemaphore.semaphore != VkSemaphore.Null)
            {
                waitSemaphores[numWaitSemaphores++] = _waitSemaphore.semaphore;
            }
            if (_lastSubmitSemaphore.semaphore != VkSemaphore.Null)
            {
                waitSemaphores[numWaitSemaphores++] = _lastSubmitSemaphore.semaphore;
            }
            var transfers = _context.CompletedTransfers;
            var waitForTransfers = transfers.value > LastWaitedTransfer;
            if (waitForTransfers)
            {
                waitSemaphores[numWaitSemaphores++] = transfers.semaphore;
            }

            var waitStages = stackalloc VkPipelineStageFlags[3];
            for (uint i = 0; i < numWaitSemaphores; ++i)
            {
                waitStages[i] = VkPipelineStageFlags.AllCommands;
            }

            var signalSemaphores = stackalloc VkSemaphore[3];
            uint numSignalSemaphores = 0;
            signalSemaphores[numSignalSemaphores++] = cmdBuf.Semaphore;
            if (_signalSemaphore.semaphore != VkSemaphore.Null)
            {
                signalSemaphores[numSignalSemaphores++] = _signalSemaphore.semaphore;
            }
            if (_presentSignalSemaphore.semaphore != VkSemaphore.Null)
            {
                signalSemaphores[numSignalSemaphores++] = _presentSignalSemaphore.semaphore;
            }

            // VkSubmitInfo has no per-semaphore value, so chain a timeline info struct when
            // one of the optional semaphores is a timeline semaphore.
            VkTimelineSemaphoreSubmitInfo timelineInfo = default;
            ulong* waitValues = stackalloc ulong[3];
            ulong* signalValues = stackalloc ulong[3];
            bool hasTimelineSemaphore =
                _waitSemaphore.value != 0 || _signalSemaphore.value != 0 || waitForTransfers;
            if (hasTimelineSemaphore)
            {
                uint waitValueIndex = 0;
                if (_waitSemaphore.semaphore != VkSemaphore.Null)
                {
                    waitValues[waitValueIndex++] = _waitSemaphore.value;
                }
                if (_lastSubmitSemaphore.semaphore != VkSemaphore.Null)
                {
                    waitValues[waitValueIndex++] = 0;
                }
                if (waitForTransfers)
                {
                    waitValues[waitValueIndex++] = transfers.value;
                }

                uint signalValueIndex = 0;
                signalValues[signalValueIndex++] = 0; // cmdBuf.Semaphore is binary.
                if (_signalSemaphore.semaphore != VkSemaphore.Null)
                {
                    signalValues[signalValueIndex++] = _signalSemaphore.value;
                }
                if (_presentSignalSemaphore.semaphore != VkSemaphore.Null)
                {
                    signalValues[signalValueIndex++] = 0;
                }

                timelineInfo = new VkTimelineSemaphoreSubmitInfo()
                {
                    waitSemaphoreValueCount = numWaitSemaphores,
                    pWaitSemaphoreValues = waitValues,
                    signalSemaphoreValueCount = numSignalSemaphores,
                    pSignalSemaphoreValues = signalValues,
                    pNext = submitInfoPNext,
                };
            }

            VkCommandBuffer commandBuffer = cmdBuf.CmdBuffer;
            VkSubmitInfo si = new()
            {
                waitSemaphoreCount = numWaitSemaphores,
                pWaitSemaphores = waitSemaphores,
                pWaitDstStageMask = waitStages,
                commandBufferCount = 1u,
                pCommandBuffers = &commandBuffer,
                signalSemaphoreCount = numSignalSemaphores,
                pSignalSemaphores = signalSemaphores,
                pNext = hasTimelineSemaphore ? (void*)&timelineInfo : submitInfoPNext,
            };

            VkResult result;
            lock (_queueSubmitLock)
            {
                result = _deviceApi.vkQueueSubmit(_queue, 1u, &si, cmdBuf.Fence);
            }

            // A successful submit has handed the command buffer to the queue. A device-loss result
            // is also treated as submitted for the same reason as Submit: the driver may have
            // consumed the buffer and it must not be recycled.
            if (result == VkResult.Success || result == VkResult.ErrorDeviceLost)
            {
                submitted = true;
            }

            if (_hasExtDeviceFault && result == VkResult.ErrorDeviceLost)
            {
                ReportDeviceFault();
            }

            ThrowIfSubmitFailed(result);

            if (waitForTransfers)
            {
                LastWaitedTransfer = transfers.value;
            }
            _lastSubmitSemaphore.semaphore = cmdBuf.Semaphore;
            _lastSubmitHandle = cmdBuf.Handle;
            ClearOneShotSemaphores(
                ref _waitSemaphore,
                ref _signalSemaphore,
                ref _presentSignalSemaphore
            );

            cmdBuf.CommitImageLayouts();
            _inFlightQueue.Enqueue(cmdBuf.Handle.BufferIndex);

            _submitCounter++;
            if (_submitCounter == 0)
            {
                _submitCounter++;
            }

            return _lastSubmitHandle;
        }
        catch
        {
            ClearOneShotSemaphores(
                ref _waitSemaphore,
                ref _signalSemaphore,
                ref _presentSignalSemaphore
            );
            if (!submitted)
            {
                RecycleFailedSubmit(cmdBuf);
            }
            else
            {
                cmdBuf.CommitImageLayouts();
            }
            throw;
        }
        finally
        {
            Monitor.Exit(SubmitLock);
        }
    }

    /// <summary>
    /// Clears the one-shot wait/signal/present semaphores configured for a single submit while
    /// preserving each slot's <c>stageMask</c> and leaving <c>_lastSubmitSemaphore</c> untouched.
    /// </summary>
    internal static void ClearOneShotSemaphores(
        ref VkSemaphoreSubmitInfo waitSemaphore,
        ref VkSemaphoreSubmitInfo signalSemaphore,
        ref VkSemaphoreSubmitInfo presentSignalSemaphore
    )
    {
        waitSemaphore.semaphore = VkSemaphore.Null;
        waitSemaphore.value = 0;
        signalSemaphore.semaphore = VkSemaphore.Null;
        signalSemaphore.value = 0;
        presentSignalSemaphore.semaphore = VkSemaphore.Null;
        presentSignalSemaphore.value = 0;
    }

    /// <summary>
    /// Ensures a queue-submit result is strictly <see cref="VkResult.Success"/>.
    /// <para>
    /// <c>CheckResult()</c> only throws on negative error codes, but a keyed-mutex acquire timeout
    /// can return positive <see cref="VkResult.Timeout"/>. Throwing <see cref="VkException"/> for
    /// every non-success result prevents recording an unexecuted command buffer as in-flight
    /// (which would leave its fence and compositor keyed-mutex wait unsignaled) and lets failed
    /// submissions recycle the command buffer and trigger output recovery.
    /// </para>
    /// </summary>
    internal static void ThrowIfSubmitFailed(VkResult result)
    {
        if (result != VkResult.Success)
        {
            throw new VkException(result, $"Vulkan queue submit failed with {result}.");
        }
    }

    /// <summary>
    /// Whether the calling thread acquired the command buffer and has not submitted it yet.
    /// </summary>
    public bool IsRecordedByCurrentThread(CommandBuffer cmdBuf)
    {
        // Command buffers are pooled, so another thread may be recording into a reused one. That thread
        // holds the lock then.
        return Monitor.IsEntered(SubmitLock) && cmdBuf.IsEncoding;
    }

    /// <summary>
    /// Makes resources released while recording, or from now on, wait for the last submit instead of the
    /// given one, which will not happen. Earlier submits may still use them.
    /// </summary>
    private void AbandonSubmit(SubmitHandle handle)
    {
        if (_nextSubmitHandle.Handle == handle.Handle)
        {
            _nextSubmitHandle = _lastSubmitHandle;
        }
        // The handles of the upload instance are numbered separately, and no task waits for one that is
        // not submitted yet.
        if (ReferenceEquals(this, _context.Immediate))
        {
            _context.RetargetDeferredTasks(handle, _lastSubmitHandle);
        }
    }

    /// <summary>
    /// Ends the Acquire→record→Submit span without submitting: drops the recorded commands, returns the
    /// buffer to the pool and releases the lock entered by <see cref="Acquire"/>. Requires
    /// <see cref="IsRecordedByCurrentThread"/>.
    /// </summary>
    /// <remarks>
    /// The configured wait semaphore is kept. It belongs to a swapchain image that is already acquired
    /// and is presented by a later submit.
    /// </remarks>
    public void Discard(CommandBuffer cmdBuf)
    {
        try
        {
            cmdBuf.AbortEncoding();
            RecycleFailedSubmit(cmdBuf);
        }
        finally
        {
            Monitor.Exit(SubmitLock);
        }
    }

    /// <summary>
    /// Returns a command buffer to the pool after a queue submit failed before it was enqueued,
    /// rolling back any CPU-tracked image layout transitions recorded into it.
    /// Without this the buffer stays neither free nor in flight, and subsequent frames emit
    /// barriers against layouts that never executed on the GPU.
    /// </summary>
    private void RecycleFailedSubmit(CommandBuffer cmdBuf)
    {
        // Must happen before the buffer becomes available, which counts as completed
        AbandonSubmit(cmdBuf.Handle);
        cmdBuf.RollbackImageLayouts();
        try
        {
            if (!cmdBuf.IsEncoding && !cmdBuf.IsAvailable)
            {
                cmdBuf.Reset();
                _freeStack.Push(cmdBuf.Handle.BufferIndex);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Failed to recycle command buffer {BufferIndex} after a failed queue submit.",
                cmdBuf.Handle.BufferIndex
            );
        }
    }

    #endregion

    #region Semaphore Configuration

    /// <param name="semaphore">The semaphore the next submit waits for.</param>
    /// <param name="value">The value to wait for if it is a timeline semaphore.</param>
    public void WaitSemaphore(in VkSemaphore semaphore, uint64_t value = 0)
    {
        HxDebug.Assert(_waitSemaphore.semaphore == VkSemaphore.Null);
        _waitSemaphore.semaphore = semaphore;
        _waitSemaphore.value = value;
    }

    public void SignalSemaphore(in VkSemaphore semaphore, uint64_t signalValue)
    {
        HxDebug.Assert(_signalSemaphore.semaphore == VkSemaphore.Null);
        _signalSemaphore.semaphore = semaphore;
        _signalSemaphore.value = signalValue;
    }

    public void SignalPresentSemaphore(in VkSemaphore semaphore)
    {
        HxDebug.Assert(_presentSignalSemaphore.semaphore == VkSemaphore.Null);
        _presentSignalSemaphore.semaphore = semaphore;
        _presentSignalSemaphore.stageMask = VkPipelineStageFlags2.AllCommands;
    }

    /// <summary>
    /// Forgets the semaphores configured for the next submit, because they are being destroyed.
    /// </summary>
    public void ClearSemaphores()
    {
        ClearOneShotSemaphores(ref _waitSemaphore, ref _signalSemaphore, ref _presentSignalSemaphore);
    }

    public VkSemaphore AcquireLastSubmitSemaphore()
    {
        var semaphore = _lastSubmitSemaphore.semaphore;
        _lastSubmitSemaphore.semaphore = VkSemaphore.Null;
        return semaphore;
    }

    #endregion

    #region Wait / Query

    public VkFence GetVkFence(SubmitHandle handle)
    {
        return handle.Empty ? VkFence.Null : _buffers[handle.BufferIndex].Fence;
    }

    public SubmitHandle GetLastSubmitHandle()
    {
        return _lastSubmitHandle;
    }

    public SubmitHandle GetNextSubmitHandle()
    {
        return _nextSubmitHandle;
    }

    /// <summary>
    /// Checks whether the submission identified by handle has completed.
    /// </summary>
    public bool IsReady(in SubmitHandle handle, bool fastCheckNoVulkan = false)
    {
        if (handle.Empty)
        {
            return true;
        }

        // Reads buffer availability/fence state that Acquire/Submit/Reset mutate under SubmitLock.
        lock (SubmitLock)
        {
            var buf = _buffers[handle.BufferIndex];

            if (buf.IsAvailable)
            {
                return true;
            }

            if (buf.Handle.SubmitId != handle.SubmitId)
            {
                // Buffer was recycled and reused — the original submission is long done.
                return true;
            }

            if (fastCheckNoVulkan)
            {
                return false;
            }

            unsafe
            {
                var fence = buf.Fence;
                return _deviceApi.vkWaitForFences(1, &fence, VkBool32.True, 0) == VkResult.Success;
            }
        }
    }

    /// <summary>
    /// Checks whether the submission has completed, or returns <see langword="false"/> while another
    /// thread is recording or submitting.
    /// </summary>
    public bool IsReadyWithoutBlocking(in SubmitHandle handle)
    {
        if (handle.Empty)
        {
            return true;
        }
        if (!Monitor.TryEnter(SubmitLock))
        {
            return false;
        }
        try
        {
            return IsReady(handle);
        }
        finally
        {
            Monitor.Exit(SubmitLock);
        }
    }

    /// <summary>
    /// Waits for a specific submission to complete. Only resets the buffer if it still
    /// belongs to the same submission (SubmitId matches). Safe to call with stale handles.
    /// </summary>
    /// <exception cref="GpuWaitTimeoutException">
    /// The GPU did not finish within <see cref="GraphicsSettings.GpuWaitTimeout"/>.
    /// </exception>
    public void Wait(in SubmitHandle handle, bool reset = true)
    {
        if (handle.Empty)
        {
            return; // Nothing was submitted. VulkanContext.WaitDeviceIdle waits for everything.
        }

        // Guards the shared free-stack/buffer state against Acquire/Submit on other threads.
        lock (SubmitLock)
        {
            var buf = _buffers[handle.BufferIndex];

            // Already available — nothing to wait for
            if (buf.IsAvailable)
            {
                return;
            }

            // Buffer was recycled and reused by a newer submission — original work is done
            if (buf.Handle.SubmitId != handle.SubmitId)
            {
                return;
            }

            // Buffer is still being recorded — shouldn't happen in correct usage
            if (buf.IsEncoding)
            {
                _logger.LogWarning("Wait called on a command buffer that is still encoding");
                return;
            }

            // Wait for this buffer's fence
            unsafe
            {
                var fence = buf.Fence;
                VulkanWait.ForFences(_deviceApi, 1, &fence);
            }

            if (reset)
            {
                RemoveFromInFlightQueue(handle.BufferIndex);
                buf.Reset();
                _freeStack.Push(handle.BufferIndex);
            }
        }
    }

    /// <summary>
    /// Removes a buffer that is recycled out of order. If it stayed in the queue, the entry would refer
    /// to its next use, and <see cref="Acquire"/> could wait for a buffer that is still being recorded.
    /// </summary>
    private void RemoveFromInFlightQueue(uint32_t bufferIndex)
    {
        for (var remaining = _inFlightQueue.Count; remaining > 0; --remaining)
        {
            var index = _inFlightQueue.Dequeue();
            if (index != bufferIndex)
            {
                _inFlightQueue.Enqueue(index);
            }
        }
    }

    /// <summary>
    /// Waits for all in-flight command buffers to complete.
    /// </summary>
    public void WaitAll(bool reset = true)
    {
        lock (SubmitLock)
        {
            unsafe
            {
                var fences = stackalloc VkFence[(int)_maxCommandBuffers];
                uint32_t numFences = 0;

                for (int i = 0; i < _maxCommandBuffers; i++)
                {
                    var buf = _buffers[i];
                    if (!buf.IsAvailable && !buf.IsEncoding)
                    {
                        fences[numFences++] = buf.Fence;
                    }
                }

                if (numFences > 0)
                {
                    VulkanWait.ForFences(_deviceApi, numFences, fences);
                }
            }

            if (reset)
            {
                _inFlightQueue.Clear();
                for (int i = 0; i < _maxCommandBuffers; i++)
                {
                    var buf = _buffers[i];
                    if (!buf.IsAvailable && !buf.IsEncoding)
                    {
                        buf.Reset();
                        _freeStack.Push((uint32_t)i);
                    }
                }
            }
        }
    }

    #endregion

    #region Secondary Command Buffers

    /// <summary>
    /// Acquires a secondary command buffer from the pool, returned in encoding state.
    /// Secondary buffers share the primary buffer's fence for lifetime tracking.
    /// </summary>
    public CommandBuffer CreateSecondaryBuffer()
    {
        lock (_secondaryBuffersLock)
        {
            foreach (var buf in _secondaryBuffers)
            {
                if (buf.IsAvailable)
                {
                    buf.BeginEncoding();
                    return buf;
                }
            }

            if (_secondaryBuffers.Count >= KMaxSecondaryCommandBuffers)
            {
                _logger.LogWarning(
                    "Maximum secondary command buffers ({MAX}) reached.",
                    KMaxSecondaryCommandBuffers
                );
                foreach (var buf in _secondaryBuffers)
                {
                    if (buf.IsAvailable)
                    {
                        buf.BeginEncoding();
                        return buf;
                    }
                }
                throw new InvalidOperationException(
                    "No secondary command buffers available. Ensure buffers are recycled after use."
                );
            }

            var newBuffer = new CommandBuffer(
                _context,
                true,
                (uint)_secondaryBuffers.Count,
                in _secondaryCommandPool,
                _queueFamilyIndex
            );
            _secondaryBuffers.Add(newBuffer);
            newBuffer.BeginEncoding();
            return newBuffer;
        }
    }

    /// <summary>
    /// Ends recording on a secondary command buffer.
    /// </summary>
    public void FinalizeSecondaryBuffer(CommandBuffer cmdBuffer)
    {
        if (!cmdBuffer.IsSecondary)
        {
            throw new InvalidOperationException("Buffer is not a secondary command buffer");
        }
        cmdBuffer.EndEncoding();
    }

    /// <summary>
    /// Returns a secondary command buffer to the pool for reuse.
    /// </summary>
    public void RecycleSecondaryBuffer(CommandBuffer cmdBuffer)
    {
        if (!cmdBuffer.IsSecondary)
        {
            return;
        }

        lock (_secondaryBuffersLock)
        {
            if (!cmdBuffer.IsAvailable)
            {
                if (cmdBuffer.IsEncoding)
                {
                    cmdBuffer.EndEncoding();
                }
                cmdBuffer.Reset();
            }
        }
    }

    #endregion

    #region Device Fault Reporting

    private unsafe void ReportDeviceFault()
    {
        VkDeviceFaultCountsEXT count = new();
        _deviceApi.vkGetDeviceFaultInfoEXT(&count, null);
        FastList<VkDeviceFaultAddressInfoKHR> addressInfo = new((int)count.addressInfoCount);
        FastList<VkDeviceFaultVendorInfoKHR> vendorInfo = new((int)count.vendorInfoCount);
        FastList<uint8_t> binary = new((int)count.vendorBinarySize);
        VkDeviceFaultInfoEXT info = new();

        using var pAddressInfos = addressInfo.GetInternalArray().Pin();
        using var pVenderInfo = vendorInfo.GetInternalArray().Pin();
        using var pBinary = binary.GetInternalArray().Pin();

        info.pAddressInfos = (VkDeviceFaultAddressInfoKHR*)pAddressInfos.Pointer;
        info.pVendorInfos = (VkDeviceFaultVendorInfoKHR*)pVenderInfo.Pointer;
        info.pVendorBinaryData = (uint8_t*)pBinary.Pointer;
        _deviceApi.vkGetDeviceFaultInfoEXT(&count, &info);

        _logger.LogWarning(
            "VK_ERROR_DEVICE_LOST: {DESCRIPTION}",
            Marshal.PtrToStringAnsi((IntPtr)info.description)
        );
        foreach (var aInfo in addressInfo)
        {
            VkDeviceSize lowerAddress = aInfo.reportedAddress & ~(aInfo.addressPrecision - 1);
            VkDeviceSize upperAddress = aInfo.reportedAddress | (aInfo.addressPrecision - 1);
            _logger.LogWarning(
                "...address range [ {LOWER_ADDR}, {UPPER_ADDR} ]: {}",
                lowerAddress,
                upperAddress,
                aInfo.addressType
            );
        }
        foreach (var vInfo in vendorInfo)
        {
            _logger.LogWarning(
                "...caused by `{DESCRIPTION}` with error code {FAULT_CODE} and data {FAULT_DATA}",
                Marshal.PtrToStringAnsi((IntPtr)vInfo.description),
                vInfo.vendorFaultCode,
                vInfo.vendorFaultData
            );
        }
        var binarySize = count.vendorBinarySize;

        if (
            info.pVendorBinaryData != null
            && binarySize >= (ulong)sizeof(VkDeviceFaultVendorBinaryHeaderVersionOneKHR)
        )
        {
            var header = (VkDeviceFaultVendorBinaryHeaderVersionOneKHR*)info.pVendorBinaryData;

            var hexDigits =
                stackalloc char[] {
                    '0',
                    '1',
                    '2',
                    '3',
                    '4',
                    '5',
                    '6',
                    '7',
                    '8',
                    '9',
                    'a',
                    'b',
                    'c',
                    'd',
                    'e',
                    'f',
                };
            var uuid = new char[VK.VK_UUID_SIZE * 2 + 1];
            for (uint32_t i = 0; i < VK.VK_UUID_SIZE; ++i)
            {
                uuid[i * 2 + 0] = hexDigits[(header->pipelineCacheUUID[i] >> 4) & 0xF];
                uuid[i * 2 + 1] = hexDigits[header->pipelineCacheUUID[i] & 0xF];
            }
            _logger.LogWarning("VkDeviceFaultVendorBinaryHeaderVersionOne:");
            _logger.LogWarning("   headerSize        : {}", header->headerSize);
            _logger.LogWarning("   headerVersion     : {}", (uint32_t)header->headerVersion);
            _logger.LogWarning("   vendorID          : {}", header->vendorID);
            _logger.LogWarning("   deviceID          : {}", header->deviceID);
            _logger.LogWarning("   driverVersion     : {}", header->driverVersion);
            _logger.LogWarning("   pipelineCacheUUID : {}", uuid);
            if (header->applicationNameOffset > 0 && header->applicationNameOffset < binarySize)
            {
                _logger.LogWarning(
                    "   applicationName   : {NAME}",
                    Marshal.PtrToStringAnsi(
                        (IntPtr)((char*)info.pVendorBinaryData + header->applicationNameOffset)
                    )
                );
            }
            _logger.LogWarning(
                "   applicationVersion: {MAJOR}.{MINOR}.{PATCH}",
                header->applicationVersion.Major,
                header->applicationVersion.Minor,
                header->applicationVersion.Patch
            );
            if (header->engineNameOffset > 0 && header->engineNameOffset < binarySize)
            {
                _logger.LogWarning(
                    "   engineName        : {NAME}",
                    Marshal.PtrToStringAnsi(
                        (IntPtr)((char*)info.pVendorBinaryData + header->engineNameOffset)
                    )
                );
            }
            _logger.LogWarning(
                "   engineVersion     : {MAJOR}.{MINOR}.{PATCH}",
                header->engineVersion.Major,
                header->engineVersion.Minor,
                header->engineVersion.Patch
            );
            _logger.LogWarning(
                "   apiVersion        : {MAJOR}.{MINOR}.{PATCH}.{VARIANT}",
                header->apiVersion.Major,
                header->apiVersion.Minor,
                header->apiVersion.Patch,
                header->apiVersion.Variant
            );
        }
    }

    #endregion

    #region Dispose
    private bool _disposedValue;

    private void Dispose(bool disposing)
    {
        if (!_disposedValue)
        {
            if (disposing)
            {
                WaitAll();
                unsafe
                {
                    for (int i = 0; i < _maxCommandBuffers; ++i)
                    {
                        _buffers[i].Dispose();
                    }

                    foreach (var buf in _secondaryBuffers)
                    {
                        buf.Dispose();
                    }
                    _secondaryBuffers.Clear();

                    _deviceApi.vkDestroyCommandPool(_commandPool, null);
                    _deviceApi.vkDestroyCommandPool(_secondaryCommandPool, null);
                }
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
