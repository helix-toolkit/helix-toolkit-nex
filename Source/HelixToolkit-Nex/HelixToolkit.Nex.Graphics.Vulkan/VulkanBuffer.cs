using System.Runtime.InteropServices;

namespace HelixToolkit.Nex.Graphics.Vulkan;

internal sealed class VulkanBuffer : IDisposable
{
    private static readonly ILogger _logger = LogManager.Create<VulkanBuffer>();
    private readonly VulkanContext? _ctx;
    public readonly VkDeviceSize BufferSize = 0;
    public readonly VkBufferUsageFlags VkUsageFlags = 0;
    public readonly VkMemoryPropertyFlags VkMemFlags = 0;

    private VkBuffer _vkBuffer = VkBuffer.Null;
    public VkBuffer VkBuffer => _vkBuffer;

    private VkDeviceMemory _vkMemory = VkDeviceMemory.Null;
    public VkDeviceMemory VkMemory => _vkMemory;

    private VmaAllocation _vmaAllocation = VmaAllocation.Null;
    public VmaAllocation VmaAllocation => _vmaAllocation;

    private VkDeviceAddress _vkDeviceAddress = 0;
    public VkDeviceAddress VkDeviceAddress => _vkDeviceAddress;

    private nint _mappedPtr = nint.Zero;
    public nint MappedPtr => _mappedPtr;

    private bool _isCoherentMemory = false;
    public bool IsCoherentMemory => _isCoherentMemory;

    public bool IsMapped => _mappedPtr != nint.Zero;

    public bool Valid =>
        _ctx is not null
        && (_vkBuffer != VkBuffer.Null || _vkMemory != VkDeviceMemory.Null)
        && BufferSize > 0;

    private ulong _dirtyVersion = 1;
    public ulong DirtyVersion => Interlocked.Read(ref _dirtyVersion);

    private ulong _syncVersion = 0;
    public ulong SyncVersion => Interlocked.Read(ref _syncVersion);

    public bool IsDirty => DirtyVersion != SyncVersion;

    // Tracks the scope of the most recent *observed* write to this buffer, used as the source scope
    // when auto-deriving a barrier so callers don't have to specify it. The engine can only observe
    // host writes (BufferSubData) and command-recorded writes (transfer/compute via dispatch deps);
    // it cannot see arbitrary shader writes. The default therefore mirrors the historical conservative
    // source (Host | ComputeShader / HostWrite | ShaderWrite) so an auto-sourced barrier is never less
    // safe than before until a tighter write is actually recorded.
    private PipelineStageFlags _lastWriteStages =
        PipelineStageFlags.Host | PipelineStageFlags.ComputeShader;
    public PipelineStageFlags LastWriteStages => _lastWriteStages;

    private AccessFlags _lastWriteAccess = AccessFlags.HostWrite | AccessFlags.ShaderWrite;
    public AccessFlags LastWriteAccess => _lastWriteAccess;

    private VulkanBuffer() { }

    public VulkanBuffer(
        VulkanContext ctx,
        VkDeviceSize bufferSize,
        VkBufferUsageFlags usage,
        VkMemoryPropertyFlags memFlags
    )
    {
        _ctx = ctx;
        VkUsageFlags = usage;
        BufferSize = bufferSize;
        VkMemFlags = memFlags;
    }

    public unsafe ResultCode Create(string? debugName = null)
    {
        HxDebug.Assert(_ctx is not null);
        // Asynchronous uploads write on the transfer queue and everything else runs on the graphics queue. Sharing the
        // buffers needs no transfer of the ownership after each upload.
        var queues = _ctx!.DeviceQueues;
        var isShared = queues.HasDedicatedTransferQueue;
        var families = stackalloc uint32_t[]
        {
            queues.GraphicsQueueFamilyIndex,
            queues.TransferQueueFamilyIndex,
        };
        VkBufferCreateInfo ci = new()
        {
            size = BufferSize,
            usage = VkUsageFlags,
            sharingMode = isShared ? VK.VK_SHARING_MODE_CONCURRENT : VK.VK_SHARING_MODE_EXCLUSIVE,
            queueFamilyIndexCount = isShared ? 2u : 0u,
            pQueueFamilyIndices = isShared ? families : null,
        };
        if (_ctx!.UseVmaAllocator)
        {
            VmaAllocationCreateInfo vmaAllocInfo = new();

            // Initialize VmaAllocation Info
            if (VkMemFlags.HasAllFlags(VK.VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT))
            {
                vmaAllocInfo = new()
                {
                    flags =
                        VmaAllocationCreateFlags.Mapped | VmaAllocationCreateFlags.HostAccessRandom,
                    requiredFlags = VK.VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT,
                    preferredFlags =
                        VK.VK_MEMORY_PROPERTY_HOST_COHERENT_BIT
                        | VK.VK_MEMORY_PROPERTY_HOST_CACHED_BIT,
                };
            }

            if (VkMemFlags.HasAllFlags(VK.VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT))
            {
                // Check if coherent buffer is available.
                VkMemoryRequirements requirements = new();
                unsafe
                {
                    _ctx!.DeviceApi.vkCreateBuffer(&ci, null, out _vkBuffer).CheckResult();
                    _ctx!.DeviceApi.vkGetBufferMemoryRequirements(_vkBuffer, &requirements);
                    _ctx!.DeviceApi.vkDestroyBuffer(_vkBuffer, null);
                }

                _vkBuffer = VkBuffer.Null;

                if (
                    (requirements.memoryTypeBits | (uint)VK.VK_MEMORY_PROPERTY_HOST_COHERENT_BIT)
                    != 0
                )
                {
                    vmaAllocInfo.requiredFlags |= VK.VK_MEMORY_PROPERTY_HOST_COHERENT_BIT;
                    _isCoherentMemory = true;
                }
            }

            vmaAllocInfo.usage = VmaMemoryUsage.Auto;
            unsafe
            {
                var ret = Vma.vmaCreateBufferWithAlignment(
                    _ctx!.VmaAllocator,
                    &ci,
                    &vmaAllocInfo,
                    16,
                    out _vkBuffer,
                    out _vmaAllocation,
                    out _
                );
                if (ret != VkResult.Success)
                {
                    return AllocationFailed(ret);
                }

                // handle memory-mapped buffers
                if (VkMemFlags.HasAllFlags(VK.VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT))
                {
                    void* mappedPtr;
                    Vma.vmaMapMemory(_ctx!.VmaAllocator, _vmaAllocation, &mappedPtr);
                    this._mappedPtr = (nint)mappedPtr;
                }
            }
        }
        else
        {
            unsafe
            {
                _ctx!.DeviceApi.vkCreateBuffer(&ci, null, out _vkBuffer);

                // back the buffer with some memory
                {
                    VkBufferMemoryRequirementsInfo2 ri = new() { buffer = _vkBuffer };
                    VkMemoryRequirements2 requirements = new();
                    _ctx!.DeviceApi.vkGetBufferMemoryRequirements2(&ri, &requirements);
                    if (
                        (
                            requirements.memoryRequirements.memoryTypeBits
                            & (uint)VK.VK_MEMORY_PROPERTY_HOST_COHERENT_BIT
                        ) != 0
                    )
                    {
                        _isCoherentMemory = true;
                    }

                    var ret = HxVkUtils.AllocateMemory2(
                        _ctx!,
                        requirements,
                        VkMemFlags,
                        out _vkMemory
                    );
                    if (ret != VkResult.Success)
                    {
                        return AllocationFailed(ret);
                    }
                    _ctx!.DeviceApi.vkBindBufferMemory(_vkBuffer, _vkMemory, 0).CheckResult();
                }

                // handle memory-mapped buffers
                if (VkMemFlags.HasAllFlags(VK.VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT))
                {
                    void* mappedPtr;
                    _ctx!.DeviceApi.vkMapMemory(_vkMemory, 0, BufferSize, 0, &mappedPtr)
                        .CheckResult();
                    this._mappedPtr = (nint)mappedPtr;
                }
            }
        }
        HxDebug.Assert(_vkBuffer != VkBuffer.Null);

        if (GraphicsSettings.EnableDebug && !string.IsNullOrEmpty(debugName))
        {
            // set debug name
            _ctx!.SetDebugObjectName(
                VK.VK_OBJECT_TYPE_BUFFER,
                (nuint)_vkBuffer,
                $"[Vk.Buf]: {debugName}"
            );
        }

        // handle shader access
        if (VkUsageFlags.HasAllFlags(VK.VK_BUFFER_USAGE_SHADER_DEVICE_ADDRESS_BIT))
        {
            VkBufferDeviceAddressInfo ai = new() { buffer = _vkBuffer };
            unsafe
            {
                _vkDeviceAddress = _ctx!.DeviceApi.vkGetBufferDeviceAddress(&ai);
            }

            HxDebug.Assert(_vkDeviceAddress != 0);
        }
        return ResultCode.Ok;
    }

    private static ResultCode AllocationFailed(VkResult reason)
    {
        _logger.LogError("Failed to allocate memory for buffer: {REASON}", reason);
        return HxVkUtils.GetAllocationError(reason);
    }

    public ResultCode BufferSubData(size_t offset, size_t size, nint data)
    {
        // only host-visible buffers can be uploaded this way
        HxDebug.Assert(IsMapped);
        if (!IsMapped)
        {
            _logger.LogError("Buffer is not mapped, cannot upload data.");
            return ResultCode.InvalidState;
        }

        if ((uint64_t)offset + size > BufferSize)
        {
            _logger.LogError(
                "Buffer access out of range: offset {OFFSET}, size {SIZE}, buffer size {BUFFER_SIZE}",
                offset,
                size,
                BufferSize
            );
            return ResultCode.ArgumentOutOfRange;
        }

        unsafe
        {
            if (data != nint.Zero)
            {
                NativeHelper.MemoryCopy((nint)(_mappedPtr + offset), data, size);
            }
            else
            {
                NativeMemory.Clear((byte*)_mappedPtr.ToPointer() + offset, size);
            }
        }

        if (!_isCoherentMemory)
        {
            FlushMappedMemory(offset, size);
        }
        // Host (CPU) write: record the source scope so a later auto-sourced barrier syncs Host->consumer.
        RecordWrite(PipelineStageFlags.Host, AccessFlags.HostWrite);
        return ResultCode.Ok;
    }

    public ResultCode GetBufferSubData(size_t offset, size_t size, nint data)
    {
        // only host-visible buffers can be downloaded this way
        HxDebug.Assert(IsMapped);

        if (!IsMapped)
        {
            _logger.LogError("Buffer is not mapped, cannot download data.");
            return ResultCode.InvalidState;
        }

        if ((uint64_t)offset + size > BufferSize)
        {
            _logger.LogError(
                "Buffer access out of range: offset {OFFSET}, size {SIZE}, buffer size {BUFFER_SIZE}",
                offset,
                size,
                BufferSize
            );
            return ResultCode.ArgumentOutOfRange;
        }

        if (!_isCoherentMemory)
        {
            InvalidateMappedMemory(offset, size);
        }

        unsafe
        {
            var src = (nint)(_mappedPtr + offset);
            NativeHelper.MemoryCopy(data, src, size);
        }
        return ResultCode.Ok;
    }

    public void FlushMappedMemory(VkDeviceSize offset, VkDeviceSize size)
    {
        HxDebug.Assert(IsMapped);
        if (!IsMapped)
        {
            return;
        }

        if (_ctx!.UseVmaAllocator)
        {
            Vma.vmaFlushAllocation(_ctx!.VmaAllocator, _vmaAllocation, offset, size);
        }
        else
        {
            unsafe
            {
                VkMappedMemoryRange range = new()
                {
                    memory = _vkMemory,
                    offset = offset,
                    size = size,
                };
                _ctx!.DeviceApi.vkFlushMappedMemoryRanges(1, &range);
            }
        }
    }

    public void InvalidateMappedMemory(VkDeviceSize offset, VkDeviceSize size)
    {
        HxDebug.Assert(IsMapped);

        if (!IsMapped)
        {
            return;
        }

        if (_ctx!.UseVmaAllocator)
        {
            Vma.vmaInvalidateAllocation(_ctx!.VmaAllocator, _vmaAllocation, offset, size);
        }
        else
        {
            unsafe
            {
                VkMappedMemoryRange range = new()
                {
                    memory = _vkMemory,
                    offset = offset,
                    size = size,
                };
                _ctx!.DeviceApi.vkInvalidateMappedMemoryRanges(1, &range);
            }
        }
    }

    public void ClearDirty()
    {
        Interlocked.Exchange(ref _syncVersion, _dirtyVersion);
    }

    public void TryClearDirty(ulong version)
    {
        Interlocked.Exchange(
            ref _syncVersion,
            Math.Max(SyncVersion, Math.Min(version, _dirtyVersion))
        );
    }

    public void MarkDirty()
    {
        Interlocked.Increment(ref _dirtyVersion);
    }

    /// <summary>
    /// Records the pipeline stage/access scope of a write to this buffer and marks it dirty.
    /// The recorded scope becomes the source scope used by auto-sourced barriers, so callers only
    /// need to specify where the buffer will next be read (the destination), not where it was written.
    /// </summary>
    /// <param name="stages">The pipeline stages that performed the write.</param>
    /// <param name="access">The access flags of the write.</param>
    public void RecordWrite(PipelineStageFlags stages, AccessFlags access)
    {
        _lastWriteStages = stages;
        _lastWriteAccess = access;
        MarkDirty();
    }

    /// <summary>
    /// Commits an in-place CPU write that was made directly through this buffer's mapped pointer:
    /// flushes the written range when the memory is non-coherent, then records a host write
    /// (<see cref="PipelineStageFlags.Host"/> / <see cref="AccessFlags.HostWrite"/>) and marks the
    /// buffer dirty so a later auto-sourced barrier synchronizes Host -> consumer correctly.
    /// </summary>
    /// <param name="offset">Byte offset of the written region.</param>
    /// <param name="size">Size of the written region in bytes.</param>
    public void CommitHostWrite(VkDeviceSize offset, VkDeviceSize size)
    {
        if (IsMapped && !_isCoherentMemory)
        {
            FlushMappedMemory(offset, size);
        }
        RecordWrite(PipelineStageFlags.Host, AccessFlags.HostWrite);
    }

    #region Transfers
    private readonly TransferGuard _transferGuard = new();

    /// <inheritdoc cref="TransferGuard.TryBegin"/>
    public bool TryBeginTransfer() => Valid && _transferGuard.TryBegin();

    /// <inheritdoc cref="TransferGuard.End"/>
    public void EndTransfer() => _transferGuard.End(_ctx!);
    #endregion

    #region IDisposable Support
    private bool _disposedValue;

    /// <summary>
    /// Destroys the native buffer without waiting for submits. Only for buffers the GPU no longer uses.
    /// </summary>
    public void DisposeImmediately() => Dispose(disposing: true, immediately: true);

    private void Dispose(bool disposing, bool immediately = false)
    {
        if (!_disposedValue)
        {
            if (disposing)
            {
                if (!Valid)
                {
                    return;
                }
                if (_ctx!.UseVmaAllocator)
                {
                    if (_mappedPtr.Valid())
                    {
                        Vma.vmaUnmapMemory(_ctx!.VmaAllocator, _vmaAllocation);
                    }
                    var buf = _vkBuffer;
                    _transferGuard.Release(
                        _ctx!,
                        () =>
                        {
                            Vma.vmaDestroyBuffer(_ctx!.VmaAllocator, buf, _vmaAllocation);
                        },
                        immediately
                    );
                }
                else
                {
                    if (_mappedPtr.Valid())
                    {
                        _ctx!.DeviceApi.vkUnmapMemory(_vkMemory);
                    }
                    var buf = _vkBuffer;
                    var mem = _vkMemory;
                    _transferGuard.Release(
                        _ctx!,
                        () =>
                        {
                            unsafe
                            {
                                _ctx!.DeviceApi.vkDestroyBuffer(buf, null);
                                _ctx!.DeviceApi.vkFreeMemory(mem, null);
                            }
                        },
                        immediately
                    );
                }
            }

            // TODO: free unmanaged resources (unmanaged objects) and override finalizer
            // TODO: set large fields to null
            _disposedValue = true;
        }
    }

    public void Dispose()
    {
        // Do not change this code. Put cleanup code in 'Dispose(bool disposing)' method
        Dispose(disposing: true);
    }
    #endregion

    public static readonly VulkanBuffer Null = new();

    public static implicit operator bool(VulkanBuffer? buffer)
    {
        return buffer is not null && buffer.Valid;
    }
}
