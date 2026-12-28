namespace HelixToolkit.Nex.Graphics.Vulkan;

internal struct MemoryRegionDesc(uint32_t offset, uint32_t size)
{
    public uint32_t Offset = offset;
    public uint32_t Size = size;
    public SubmitHandle Handle = SubmitHandle.Null;
}

internal sealed class VulkanStagingDevice : IDisposable
{
    private const uint32_t KStagingBufferAlignment = 16; // updated to support BC7 compressed image
    private const uint32_t KMinBufferSize = 4u * 2048u * 2048u;

    private static readonly ILogger _logger = LogManager.Create<VulkanStagingDevice>();

    private readonly VulkanContext _ctx;
    private readonly uint32_t _maxBufferSize;
    private readonly FastList<MemoryRegionDesc> _regions = [];

    private BufferResource _stagingBuffer = BufferResource.Null;
    private uint32_t _stagingBufferSize = 0;

    /// <summary>Why there is no staging buffer.</summary>
    private ResultCode _stagingBufferError = ResultCode.InvalidState;
    private uint32_t _stagingBufferCounter = 0;

    public VulkanStagingDevice(in VulkanContext ctx)
    {
        this._ctx = ctx;
        ref readonly var limits = ref this._ctx.GetVkPhysicalDeviceProperties().limits;

        // use default value of 128Mb clamped to the max limits
        _maxBufferSize =
            Math.Min(limits.maxStorageBufferRange, 128u * 1024u * 1024u) & ~(KStagingBufferAlignment - 1);

        HxDebug.Assert(KMinBufferSize <= _maxBufferSize);
    }

    public ResultCode BufferSubData(
        in VulkanBuffer buffer,
        size_t dstOffset,
        size_t size,
        nint data
    )
    {
        HxDebug.Assert(_ctx.UploadImmediate is not null);
        if (buffer.IsMapped)
        {
            return buffer.BufferSubData(dstOffset, size, data);
        }
        // Hold the upload instance's lock for the whole operation: the staging-region bookkeeping
        // below (GetNextFreeOffset / InsertRegion / EnsureStagingBufferSize) plus the Acquire→Submit
        // it drives must be atomic against other upload threads and the render thread's mipmap /
        // read-back use of this same instance. Reentrant, so the nested Acquire/Submit calls are fine.
        lock (_ctx.UploadImmediate!.SubmitLock)
        {
            while (size > 0)
            {
                // get next staging buffer free offset
                MemoryRegionDesc desc = GetNextFreeOffset(size);
                uint32_t chunkSize = Math.Min(size, desc.Size);

                // Resolved last, since reserving a region can replace the staging buffer
                var stagingBuffer = _ctx.BuffersPool.Get(this._stagingBuffer.Handle);
                if (!stagingBuffer)
                {
                    _logger.LogError("Staging buffer is not valid, cannot upload data.");
                    return _stagingBufferError;
                }

                // copy data into staging buffer
                var result = stagingBuffer!.BufferSubData(desc.Offset, chunkSize, data);
                if (result != ResultCode.Ok)
                {
                    InsertRegion(desc);
                    return result;
                }

                // do the transfer
                VkBufferCopy copy = new()
                {
                    srcOffset = desc.Offset,
                    dstOffset = dstOffset,
                    size = chunkSize,
                };

                var cmdBuf = Acquire(desc);
                unsafe
                {
                    _ctx.DeviceApi.vkCmdCopyBuffer(
                        cmdBuf.CmdBuffer,
                        stagingBuffer.VkBuffer,
                        buffer.VkBuffer,
                        1,
                        &copy
                    );

                    VkBufferMemoryBarrier barrier = new()
                    {
                        srcAccessMask = VK.VK_ACCESS_TRANSFER_WRITE_BIT,
                        dstAccessMask = 0,
                        srcQueueFamilyIndex = VK.VK_QUEUE_FAMILY_IGNORED,
                        dstQueueFamilyIndex = VK.VK_QUEUE_FAMILY_IGNORED,
                        buffer = buffer.VkBuffer,
                        offset = dstOffset,
                        size = chunkSize,
                    };
                    VkPipelineStageFlags dstMask = VK.VK_PIPELINE_STAGE_ALL_COMMANDS_BIT;
                    // Storage and uniform buffers (including those read through buffer device
                    // addresses) must be made visible to shader reads.
                    if (buffer.VkUsageFlags.HasAllFlags(VK.VK_BUFFER_USAGE_STORAGE_BUFFER_BIT))
                    {
                        barrier.dstAccessMask |= VK.VK_ACCESS_SHADER_READ_BIT;
                    }
                    if (buffer.VkUsageFlags.HasAllFlags(VK.VK_BUFFER_USAGE_UNIFORM_BUFFER_BIT))
                    {
                        barrier.dstAccessMask |= VK.VK_ACCESS_UNIFORM_READ_BIT;
                    }
                    if (buffer.VkUsageFlags.HasAllFlags(VK.VK_BUFFER_USAGE_INDIRECT_BUFFER_BIT))
                    {
                        dstMask |= VK.VK_PIPELINE_STAGE_DRAW_INDIRECT_BIT;
                        barrier.dstAccessMask |= VK.VK_ACCESS_INDIRECT_COMMAND_READ_BIT;
                    }
                    if (buffer.VkUsageFlags.HasAllFlags(VK.VK_BUFFER_USAGE_INDEX_BUFFER_BIT))
                    {
                        dstMask |= VK.VK_PIPELINE_STAGE_VERTEX_INPUT_BIT;
                        barrier.dstAccessMask |= VK.VK_ACCESS_INDEX_READ_BIT;
                    }
                    if (buffer.VkUsageFlags.HasAllFlags(VK.VK_BUFFER_USAGE_VERTEX_BUFFER_BIT))
                    {
                        dstMask |= VK.VK_PIPELINE_STAGE_VERTEX_INPUT_BIT;
                        barrier.dstAccessMask |= VK.VK_ACCESS_VERTEX_ATTRIBUTE_READ_BIT;
                    }
                    if (
                        buffer.VkUsageFlags.HasAllFlags(
                            VK.VK_BUFFER_USAGE_ACCELERATION_STRUCTURE_BUILD_INPUT_READ_ONLY_BIT_KHR
                        )
                    )
                    {
                        dstMask |= VK.VK_PIPELINE_STAGE_ACCELERATION_STRUCTURE_BUILD_BIT_KHR;
                        barrier.dstAccessMask |= VK.VK_ACCESS_MEMORY_READ_BIT;
                    }
                    _ctx.DeviceApi.vkCmdPipelineBarrier(
                        cmdBuf.CmdBuffer,
                        VK.VK_PIPELINE_STAGE_TRANSFER_BIT,
                        dstMask,
                        new VkDependencyFlags { },
                        0,
                        null,
                        1,
                        &barrier,
                        0,
                        null
                    );
                    Submit(cmdBuf, desc);

                    size -= chunkSize;
                    data = (nint)((uint8_t*)data + chunkSize);
                    dstOffset += chunkSize;
                }
            }
            return ResultCode.Ok;
        }
    }

    public ResultCode ImageData2D(
        in VulkanImage image,
        in VkRect2D imageRegion,
        uint32_t baseMipLevel,
        uint32_t numMipLevels,
        uint32_t baseLayer,
        uint32_t numLayers,
        VkFormat format,
        nint data,
        size_t dataSize
    )
    {
        HxDebug.Assert(numMipLevels <= Constants.MAX_MIP_LEVELS);

        // Atomic against concurrent render-thread / upload-thread use (see BufferSubData).
        lock (_ctx.UploadImmediate!.SubmitLock)
        {
            uint32_t numPlanes = image.ImageFormat.GetNumImagePlanes();
            var texFormat = format.ToFormat();
            if (
                (uint64_t)baseMipLevel + numMipLevels > image.NumLevels
                || (uint64_t)baseLayer + numLayers > image.NumLayers
            )
            {
                _logger.LogError(
                    "Image upload out of range: mip levels {BASE_LEVEL}+{NUM_LEVELS} of {IMAGE_LEVELS}, layers {BASE_LAYER}+{NUM_LAYERS} of {IMAGE_LAYERS}",
                    baseMipLevel,
                    numMipLevels,
                    image.NumLevels,
                    baseLayer,
                    numLayers,
                    image.NumLayers
                );
                return ResultCode.ArgumentOutOfRange;
            }
            if (baseMipLevel > 0)
            {
                HxDebug.Assert(
                    imageRegion.offset.x == 0
                        && imageRegion.offset.y == 0
                        && imageRegion.extent.width
                            == Math.Max(1u, image.Extent.width >> (int)baseMipLevel)
                        && imageRegion.extent.height
                            == Math.Max(1u, image.Extent.height >> (int)baseMipLevel),
                    "Uploading mip-levels with an image region that is smaller than the base mip level is not supported"
                );
            }

            // find the storage size of the region for all mip-levels being uploaded
            uint64_t layerStorageSize = 0;
            if (numPlanes > 1)
            {
                for (uint32_t plane = 0; plane < numPlanes; ++plane)
                {
                    layerStorageSize += HxVkUtils.GetTextureBytesPerPlane(
                        imageRegion.extent.width,
                        imageRegion.extent.height,
                        texFormat,
                        plane
                    );
                }
            }
            else
            {
                for (uint32_t i = 0; i < numMipLevels; ++i)
                {
                    layerStorageSize += HxVkUtils.GetTextureBytesPerLayer(
                        imageRegion.extent.width,
                        imageRegion.extent.height,
                        texFormat,
                        i
                    );
                }
            }
            uint64_t storageSize64 = layerStorageSize * numLayers;
            if (!ValidateDataSize(storageSize64, dataSize))
            {
                return ResultCode.ArgumentOutOfRange;
            }
            if (storageSize64 > _maxBufferSize)
            {
                if (numPlanes > 1)
                {
                    _logger.LogError(
                        "Multi-planar image of {SIZE} bytes exceeds the maximum staging buffer size of {MAX_SIZE} bytes.",
                        storageSize64,
                        _maxBufferSize
                    );
                    return ResultCode.OutOfMemory;
                }
                return ImageData2DInChunks(
                    image,
                    imageRegion,
                    baseMipLevel,
                    numMipLevels,
                    baseLayer,
                    numLayers,
                    texFormat,
                    data
                );
            }

            var storageSize = (uint32_t)storageSize64;
            var result = StageData(data, storageSize, out var desc, out var stagingBuffer);
            if (result != ResultCode.Ok)
            {
                return result;
            }

            var cmdBuf = Acquire(desc);

            uint32_t offset = 0;

            if (numPlanes > 1)
            {
                HxDebug.Assert(baseLayer == 0 && baseMipLevel == 0);
                HxDebug.Assert(numLayers == 1 && numMipLevels == 1);
                HxDebug.Assert(imageRegion.offset.x == 0 && imageRegion.offset.y == 0);
                HxDebug.Assert(image.ImageType == VK.VK_IMAGE_TYPE_2D);
                HxDebug.Assert(
                    image.Extent.width == imageRegion.extent.width
                        && image.Extent.height == imageRegion.extent.height
                );
            }

            VkImageAspectFlags imageAspect = VK.VK_IMAGE_ASPECT_COLOR_BIT;

            if (numPlanes == 2)
            {
                imageAspect = VK.VK_IMAGE_ASPECT_PLANE_0_BIT | VK.VK_IMAGE_ASPECT_PLANE_1_BIT;
            }
            if (numPlanes == 3)
            {
                imageAspect =
                    VK.VK_IMAGE_ASPECT_PLANE_0_BIT
                    | VK.VK_IMAGE_ASPECT_PLANE_1_BIT
                    | VK.VK_IMAGE_ASPECT_PLANE_2_BIT;
            }

            // https://registry.khronos.org/KTX/specs/1.0/ktxspec.v1.html
            for (uint32_t mipLevel = 0; mipLevel < numMipLevels; ++mipLevel)
            {
                for (uint32_t layer = 0; layer < numLayers; ++layer)
                {
                    uint32_t currentMipLevel = baseMipLevel + mipLevel;
                    uint32_t currentLayer = baseLayer + layer;
                    HxDebug.Assert(currentMipLevel < image.NumLevels);
                    HxDebug.Assert(mipLevel < image.NumLevels);
                    HxDebug.Assert(currentLayer < image.NumLayers);

                    // 1. Transition initial image layout into TRANSFER_DST_OPTIMAL
                    BeginImageUpload(
                        cmdBuf,
                        image,
                        new VkImageSubresourceRange(imageAspect, currentMipLevel, 1, currentLayer, 1)
                    );

                    // 2. Copy the pixel data from the staging buffer into the image
                    uint32_t planeOffset = 0;
                    for (uint32_t plane = 0; plane != numPlanes; plane++)
                    {
                        var extent = HxVkUtils.GetImagePlaneExtent(
                            new VkExtent2D
                            {
                                width = Math.Max(1u, imageRegion.extent.width >> (int)mipLevel),
                                height = Math.Max(1u, imageRegion.extent.height >> (int)mipLevel),
                            },
                            format.ToFormat(),
                            plane
                        );
                        VkRect2D region = new()
                        {
                            offset = new VkOffset2D()
                            {
                                x = imageRegion.offset.x >> (int)mipLevel,
                                y = imageRegion.offset.y >> (int)mipLevel,
                            },
                            extent = extent,
                        };
                        VkBufferImageCopy copy = new()
                        {
                            // the offset for this level is at the start of all mip-levels plus the size of all previous mip-levels being uploaded
                            bufferOffset = desc.Offset + offset + planeOffset,
                            bufferRowLength = 0,
                            bufferImageHeight = 0,
                            imageSubresource = new VkImageSubresourceLayers
                            {
                                aspectMask =
                                    numPlanes > 1
                                        ? (VkImageAspectFlags)(
                                            (uint)VkImageAspectFlags.Plane0 << (int)plane
                                        )
                                        : imageAspect,
                                mipLevel = currentMipLevel,
                                baseArrayLayer = currentLayer,
                                layerCount = 1,
                            },
                            imageOffset =
                        {
                            x = region.offset.x,
                            y = region.offset.y,
                            z = 0,
                        },
                            imageExtent =
                        {
                            width = region.extent.width,
                            height = region.extent.height,
                            depth = 1u,
                        },
                        };
                        unsafe
                        {
                            _ctx.DeviceApi.vkCmdCopyBufferToImage(
                                cmdBuf.CmdBuffer,
                                stagingBuffer!.VkBuffer,
                                image.Image,
                                VK.VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
                                1,
                                &copy
                            );
                        }
                        planeOffset += (uint32_t)HxVkUtils.GetTextureBytesPerPlane(
                            imageRegion.extent.width,
                            imageRegion.extent.height,
                            format.ToFormat(),
                            plane
                        );
                    }

                    // 3. Transition TRANSFER_DST_OPTIMAL into SHADER_READ_ONLY_OPTIMAL
                    EndImageUpload(
                        cmdBuf,
                        image,
                        new VkImageSubresourceRange(imageAspect, currentMipLevel, 1, currentLayer, 1)
                    );

                    offset += (uint32_t)HxVkUtils.GetTextureBytesPerLayer(
                        imageRegion.extent.width,
                        imageRegion.extent.height,
                        texFormat,
                        mipLevel
                    );
                }
            }

            cmdBuf.RecordImageLayoutBeforeTransition(image);
            image.ImageLayout = VK.VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;

            Submit(cmdBuf, desc);
            return ResultCode.Ok;
        }
    }

    /// <summary>
    /// Uploads an image region that is larger than the maximum staging buffer size, by copying
    /// batches of rows. The caller holds the submit lock and has validated the arguments.
    /// </summary>
    private ResultCode ImageData2DInChunks(
        VulkanImage image,
        VkRect2D imageRegion,
        uint32_t baseMipLevel,
        uint32_t numMipLevels,
        uint32_t baseLayer,
        uint32_t numLayers,
        Format format,
        nint data
    )
    {
        ref var props = ref TextureFormatProperties.GetProperty(format);
        uint32_t blockWidth = Math.Max((uint32_t)props.BlockWidth, 1u);
        uint32_t blockHeight = Math.Max((uint32_t)props.BlockHeight, 1u);
        // Smaller than the staging buffer, so that the CPU can fill one chunk while the GPU copies another
        uint32_t maxChunkSize = _maxBufferSize / 4;
        EnsureStagingBufferSize(2 * maxChunkSize);

        for (uint32_t mip = 0; mip < numMipLevels; ++mip)
        {
            uint32_t width = Math.Max(1u, imageRegion.extent.width >> (int)mip);
            uint32_t height = Math.Max(1u, imageRegion.extent.height >> (int)mip);
            uint32_t rowSize = (width + blockWidth - 1) / blockWidth * props.BytesPerBlock;
            uint32_t numRows = (height + blockHeight - 1) / blockHeight;
            uint32_t maxRowsPerChunk = Math.Max(1u, maxChunkSize / rowSize);

            for (uint32_t layer = 0; layer < numLayers; ++layer)
            {
                var subresource = new VkImageSubresourceRange(
                    VK.VK_IMAGE_ASPECT_COLOR_BIT,
                    baseMipLevel + mip,
                    1,
                    baseLayer + layer,
                    1
                );
                for (uint32_t row = 0; row < numRows;)
                {
                    uint32_t chunkRows = Math.Min(maxRowsPerChunk, numRows - row);
                    uint32_t chunkSize = chunkRows * rowSize;
                    var result = StageData(data, chunkSize, out var desc, out var stagingBuffer);
                    if (result != ResultCode.Ok)
                    {
                        return result;
                    }

                    var cmdBuf = Acquire(desc);
                    if (row == 0)
                    {
                        BeginImageUpload(cmdBuf, image, subresource);
                    }

                    uint32_t y = row * blockHeight;
                    VkBufferImageCopy copy = new()
                    {
                        bufferOffset = desc.Offset,
                        imageSubresource = new VkImageSubresourceLayers(
                            VK.VK_IMAGE_ASPECT_COLOR_BIT,
                            baseMipLevel + mip,
                            baseLayer + layer,
                            1
                        ),
                        imageOffset = new VkOffset3D(
                            imageRegion.offset.x >> (int)mip,
                            (imageRegion.offset.y >> (int)mip) + (int32_t)y,
                            0
                        ),
                        imageExtent = new VkExtent3D(
                            width,
                            Math.Min(chunkRows * blockHeight, height - y),
                            1
                        ),
                    };
                    unsafe
                    {
                        _ctx.DeviceApi.vkCmdCopyBufferToImage(
                            cmdBuf.CmdBuffer,
                            stagingBuffer!.VkBuffer,
                            image.Image,
                            VK.VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
                            1,
                            &copy
                        );
                    }

                    row += chunkRows;
                    data += (nint)chunkSize;
                    if (row == numRows)
                    {
                        EndImageUpload(cmdBuf, image, subresource);
                        if (mip == numMipLevels - 1 && layer == numLayers - 1)
                        {
                            cmdBuf.RecordImageLayoutBeforeTransition(image);
                            image.ImageLayout = VK.VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;
                        }
                    }
                    Submit(cmdBuf, desc);
                }
            }
        }
        return ResultCode.Ok;
    }

    /// <summary>
    /// Checks that the source data of an upload, or the destination of a download, covers all bytes
    /// that will be copied.
    /// </summary>
    private static bool ValidateDataSize(uint64_t requiredSize, size_t dataSize)
    {
        if (requiredSize > 0 && requiredSize <= dataSize)
        {
            return true;
        }
        _logger.LogError(
            "Image range requires {REQUIRED_SIZE} bytes but the data size is {DATA_SIZE} bytes.",
            requiredSize,
            dataSize
        );
        return false;
    }

    /// <summary>
    /// Reserves a contiguous region of the staging buffer, waiting for pending uploads if necessary.
    /// </summary>
    private ResultCode ReserveRegion(
        uint32_t size,
        out MemoryRegionDesc desc,
        out VulkanBuffer? stagingBuffer
    )
    {
        desc = default;
        stagingBuffer = null;
        if (size > _maxBufferSize)
        {
            _logger.LogError(
                "Cannot stage {SIZE} contiguous bytes. The maximum staging buffer size is {MAX_SIZE} bytes.",
                size,
                _maxBufferSize
            );
            return ResultCode.OutOfMemory;
        }

        desc = GetNextFreeOffset(size);
        if (desc.Size < size && !_stagingBuffer.Empty)
        {
            WaitAndReset();
            desc = GetNextFreeOffset(size);
        }

        // Resolved last, since reserving a region can replace the staging buffer
        stagingBuffer = _ctx.BuffersPool.Get(_stagingBuffer.Handle);
        if (!stagingBuffer || desc.Size < size)
        {
            _logger.LogError("Staging buffer is not valid, cannot transfer {SIZE} bytes.", size);
            return stagingBuffer ? ResultCode.InvalidState : _stagingBufferError;
        }
        return ResultCode.Ok;
    }

    /// <summary>
    /// Copies data into a reserved region of the staging buffer.
    /// </summary>
    private ResultCode StageData(
        nint data,
        uint32_t size,
        out MemoryRegionDesc desc,
        out VulkanBuffer? stagingBuffer
    )
    {
        var result = ReserveRegion(size, out desc, out stagingBuffer);
        if (result != ResultCode.Ok)
        {
            return result;
        }
        result = stagingBuffer!.BufferSubData(desc.Offset, size, data);
        if (result != ResultCode.Ok)
        {
            InsertRegion(desc);
        }
        return result;
    }

    private void BeginImageUpload(
        CommandBuffer cmdBuf,
        VulkanImage image,
        in VkImageSubresourceRange range
    )
    {
        // Earlier frames may still read or write an image that was used before
        var isNew = image.ImageLayout == VK.VK_IMAGE_LAYOUT_UNDEFINED;
        _ctx.ImageMemoryBarrier2(
            cmdBuf.CmdBuffer,
            image.Image,
            new StageAccess2
            {
                Stage = isNew ? VkPipelineStageFlags2.TopOfPipe : VkPipelineStageFlags2.AllCommands,
                Access = isNew ? VkAccessFlags2.None : VkAccessFlags2.MemoryWrite,
            },
            new StageAccess2
            {
                Stage = VkPipelineStageFlags2.Transfer,
                Access = VkAccessFlags2.TransferWrite,
            },
            VK.VK_IMAGE_LAYOUT_UNDEFINED,
            VK.VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
            range
        );
    }

    private void EndImageUpload(
        CommandBuffer cmdBuf,
        VulkanImage image,
        in VkImageSubresourceRange range
    )
    {
        _ctx.ImageMemoryBarrier2(
            cmdBuf.CmdBuffer,
            image.Image,
            new StageAccess2
            {
                Stage = VkPipelineStageFlags2.Transfer,
                Access = VkAccessFlags2.TransferWrite,
            },
            new StageAccess2
            {
                Stage = VkPipelineStageFlags2.AllCommands,
                Access = VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite,
            },
            VK.VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
            VK.VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,
            range
        );
    }

    /// <summary>
    /// Uploads mip levels of a 3D image. The previous contents of a level are discarded, so only
    /// whole levels can be uploaded.
    /// </summary>
    /// <param name="extent">The extent of the first uploaded mip level.</param>
    /// <param name="data">The tightly packed slices of the first mip level, followed by the next levels.</param>
    public ResultCode ImageData3D(
        in VulkanImage image,
        in VkOffset3D offset,
        in VkExtent3D extent,
        uint32_t baseMipLevel,
        uint32_t numMipLevels,
        VkFormat format,
        nint data,
        size_t dataSize
    )
    {
        if ((uint64_t)baseMipLevel + numMipLevels > image.NumLevels)
        {
            _logger.LogError(
                "3D image upload out of range: mip levels {BASE_LEVEL}+{NUM_LEVELS} of {IMAGE_LEVELS}",
                baseMipLevel,
                numMipLevels,
                image.NumLevels
            );
            return ResultCode.ArgumentOutOfRange;
        }
        if (
            offset.x != 0
            || offset.y != 0
            || offset.z != 0
            || extent.width != Math.Max(1u, image.Extent.width >> (int)baseMipLevel)
            || extent.height != Math.Max(1u, image.Extent.height >> (int)baseMipLevel)
            || extent.depth != Math.Max(1u, image.Extent.depth >> (int)baseMipLevel)
        )
        {
            _logger.LogError("Uploading a part of a 3D image is not supported.");
            return ResultCode.NotSupported;
        }

        var texFormat = format.ToFormat();
        uint64_t totalSize = 0;
        for (uint32_t i = 0; i < numMipLevels; ++i)
        {
            totalSize +=
                HxVkUtils.GetTextureBytesPerLayer(extent.width, extent.height, texFormat, i)
                * Math.Max(1u, extent.depth >> (int)i);
        }
        if (!ValidateDataSize(totalSize, dataSize))
        {
            return ResultCode.ArgumentOutOfRange;
        }

        // Atomic against concurrent render-thread / upload-thread use (see BufferSubData).
        lock (_ctx.UploadImmediate!.SubmitLock)
        {
            for (uint32_t i = 0; i < numMipLevels; ++i)
            {
                var levelExtent = new VkExtent3D(
                    Math.Max(1u, extent.width >> (int)i),
                    Math.Max(1u, extent.height >> (int)i),
                    Math.Max(1u, extent.depth >> (int)i)
                );
                uint64_t sliceBytes = HxVkUtils.GetTextureBytesPerLayer(
                    levelExtent.width,
                    levelExtent.height,
                    texFormat,
                    0
                );
                var result = VolumeLevelData(image, baseMipLevel + i, levelExtent, sliceBytes, data);
                if (result != ResultCode.Ok)
                {
                    return result;
                }
                data += (nint)(sliceBytes * levelExtent.depth);
            }
            return ResultCode.Ok;
        }
    }

    /// <summary>
    /// Uploads one mip level of a 3D image in batches of slices. The caller holds the submit lock and
    /// has validated the arguments.
    /// </summary>
    private ResultCode VolumeLevelData(
        VulkanImage image,
        uint32_t mipLevel,
        VkExtent3D extent,
        uint64_t sliceBytes64,
        nint data
    )
    {
        if (sliceBytes64 > _maxBufferSize)
        {
            _logger.LogError(
                "3D image slice of {SIZE} bytes exceeds the maximum staging buffer size of {MAX_SIZE} bytes.",
                sliceBytes64,
                _maxBufferSize
            );
            return ResultCode.OutOfMemory;
        }

        uint32_t sliceBytes = (uint32_t)sliceBytes64;
        uint32_t maxSlicesPerBatch = Math.Max(
            1u,
            Math.Min(_ctx.Config.MaxStagingBufferSize, _maxBufferSize) / sliceBytes
        );
        var range = new VkImageSubresourceRange(VK.VK_IMAGE_ASPECT_COLOR_BIT, mipLevel, 1, 0, 1);

        for (uint32_t z = 0; z < extent.depth;)
        {
            uint32_t batchSlices = Math.Min(extent.depth - z, maxSlicesPerBatch);
            uint32_t batchBytes = sliceBytes * batchSlices;
            var result = StageData(data, batchBytes, out var desc, out var stagingBuffer);
            if (result != ResultCode.Ok)
            {
                return result;
            }

            var cmdBuf = Acquire(desc);
            if (z == 0)
            {
                BeginImageUpload(cmdBuf, image, range);
            }
            unsafe
            {
                VkBufferImageCopy2 copy = new()
                {
                    bufferOffset = desc.Offset,
                    bufferRowLength = 0,
                    bufferImageHeight = 0,
                    imageSubresource = new VkImageSubresourceLayers(
                        VK.VK_IMAGE_ASPECT_COLOR_BIT,
                        mipLevel,
                        0,
                        1
                    ),
                    imageOffset = new VkOffset3D(0, 0, (int32_t)z),
                    imageExtent = new VkExtent3D(extent.width, extent.height, batchSlices),
                };

                VkCopyBufferToImageInfo2 copyInfo = new()
                {
                    srcBuffer = stagingBuffer!.VkBuffer,
                    dstImage = image.Image,
                    dstImageLayout = VK.VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
                    regionCount = 1,
                    pRegions = &copy,
                };
                _ctx.DeviceApi.vkCmdCopyBufferToImage2(cmdBuf.CmdBuffer, &copyInfo);
            }

            z += batchSlices;
            data += (nint)batchBytes;
            if (z == extent.depth)
            {
                EndImageUpload(cmdBuf, image, range);
                cmdBuf.RecordImageLayoutBeforeTransition(image);
                image.ImageLayout = VK.VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;
            }

            Submit(cmdBuf, desc);
        }
        return ResultCode.Ok;
    }

    public ResultCode GetBufferData(
        in VulkanBuffer buffer,
        size_t offset,
        nint outData,
        size_t outDataSize
    )
    {
        if ((uint64_t)offset + outDataSize > buffer.BufferSize)
        {
            _logger.LogError(
                "Buffer download out of range: offset {OFFSET}, size {SIZE}, buffer size {BUFFER_SIZE}",
                offset,
                outDataSize,
                buffer.BufferSize
            );
            return ResultCode.ArgumentOutOfRange;
        }
        // Atomic against concurrent render-thread / upload-thread use (see BufferSubData).
        lock (_ctx.UploadImmediate!.SubmitLock)
        {
            while (outDataSize > 0)
            {
                uint32_t chunkSize = Math.Min(outDataSize, _maxBufferSize);
                var result = GetBufferDataChunk(buffer, offset, outData, chunkSize);
                if (result != ResultCode.Ok)
                {
                    return result;
                }
                offset += chunkSize;
                outData += (nint)chunkSize;
                outDataSize -= chunkSize;
            }
            return ResultCode.Ok;
        }
    }

    private ResultCode GetBufferDataChunk(
        VulkanBuffer buffer,
        size_t offset,
        nint outData,
        uint32_t size
    )
    {
        var result = ReserveRegion(size, out var desc, out var stagingBuffer);
        if (result != ResultCode.Ok)
        {
            return result;
        }

        var cmdBuf = Acquire(desc);

        // 1. Transition to VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL
        _ctx.BufferBarrier2(
            cmdBuf.CmdBuffer,
            buffer,
            VkPipelineStageFlags2.AllCommands,
            VkPipelineStageFlags2.Transfer
        );

        VkBufferCopy copy = new()
        {
            srcOffset = offset,
            dstOffset = desc.Offset,
            size = size,
        };

        unsafe
        {
            _ctx.DeviceApi.vkCmdCopyBuffer(
                cmdBuf.CmdBuffer,
                buffer.VkBuffer,
                stagingBuffer!.VkBuffer,
                1,
                &copy
            );
        }

        // Waiting for the fence does not make the copied data visible to the CPU
        _ctx.BufferBarrier2Explicit(
            cmdBuf.CmdBuffer,
            stagingBuffer!,
            VkPipelineStageFlags2.Transfer,
            VkPipelineStageFlags2.Host,
            VkAccessFlags2.TransferWrite,
            VkAccessFlags2.HostRead,
            desc.Offset,
            desc.Size
        );

        Submit(cmdBuf, desc);

        WaitAndReset();

        if (!stagingBuffer.IsCoherentMemory)
        {
            stagingBuffer.InvalidateMappedMemory(desc.Offset, desc.Size);
        }

        // 3. Copy data from staging buffer into data
        NativeHelper.MemoryCopy(
            outData,
            (nint)(stagingBuffer.MappedPtr + desc.Offset),
            size
        );

        // 4. Transition back to the initial image layout
        var cmdBuf2 = _ctx.UploadImmediate!.Acquire();

        _ctx.BufferBarrier2(
            cmdBuf2.CmdBuffer,
            buffer,
            VkPipelineStageFlags2.Transfer,
            VkPipelineStageFlags2.AllCommands
        );

        _ctx.UploadImmediate!.Wait(_ctx.UploadImmediate!.Submit(cmdBuf2));
        return ResultCode.Ok;
    }

    public ResultCode GetImageData(
        in VulkanImage image,
        in VkOffset3D offset,
        in VkExtent3D extent,
        in VkImageSubresourceRange range,
        VkFormat format,
        nint outData,
        size_t outDataSize
    )
    {
        HxDebug.Assert(image.ImageLayout != VK.VK_IMAGE_LAYOUT_UNDEFINED);
        HxDebug.Assert(range.layerCount == 1);

        var texFormat = format.ToFormat();
        ref var props = ref TextureFormatProperties.GetProperty(texFormat);
        if ((props.Depth && props.Stencil) || props.NumPlanes > 1)
        {
            // Every aspect or plane needs a copy of its own
            _logger.LogError("Downloading textures of format {FORMAT} is not supported.", texFormat);
            return ResultCode.NotSupported;
        }

        // 24-bit depth is copied as 32 bits per pixel
        uint64_t storageSize64 =
            extent.depth
            * (
                texFormat == Format.Z_UN24
                    ? (uint64_t)extent.width * extent.height * 4
                    : HxVkUtils.GetTextureBytesPerLayer(extent.width, extent.height, texFormat, 0)
            );
        if (!ValidateDataSize(storageSize64, outDataSize))
        {
            return ResultCode.ArgumentOutOfRange;
        }
        if (storageSize64 > _maxBufferSize)
        {
            _logger.LogError(
                "Cannot download {SIZE} bytes at once. Download regions of at most {MAX_SIZE} bytes instead.",
                storageSize64,
                _maxBufferSize
            );
            return ResultCode.OutOfMemory;
        }
        var storageSize = (uint32_t)storageSize64;

        // Atomic against concurrent render-thread / upload-thread use (see BufferSubData).
        lock (_ctx.UploadImmediate!.SubmitLock)
        {
            var result = ReserveRegion(storageSize, out var desc, out var stagingBuffer);
            if (result != ResultCode.Ok)
            {
                return result;
            }

            var cmdBuf = Acquire(desc);

            // 1. Transition to VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, after all commands that may write to it
            _ctx.ImageMemoryBarrier2(
                cmdBuf.CmdBuffer,
                image.Image,
                new StageAccess2
                {
                    Stage = VkPipelineStageFlags2.AllCommands,
                    Access = VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite,
                },
                new StageAccess2
                {
                    Stage = VkPipelineStageFlags2.Transfer,
                    Access = VkAccessFlags2.TransferRead,
                },
                image.ImageLayout,
                VK.VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,
                range
            );

            // 2.  Copy the pixel data from the image into the staging buffer
            VkBufferImageCopy copy = new()
            {
                bufferOffset = desc.Offset,
                bufferRowLength = 0,
                bufferImageHeight = 0,
                imageSubresource = new VkImageSubresourceLayers
                {
                    aspectMask = range.aspectMask,
                    mipLevel = range.baseMipLevel,
                    baseArrayLayer = range.baseArrayLayer,
                    layerCount = range.layerCount,
                },
                imageOffset = offset,
                imageExtent = extent,
            };
            unsafe
            {
                _ctx.DeviceApi.vkCmdCopyImageToBuffer(
                    cmdBuf.CmdBuffer,
                    image.Image,
                    VK.VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,
                    stagingBuffer!.VkBuffer,
                    1,
                    &copy
                );
            }

            // Waiting for the fence does not make the copied data visible to the CPU
            _ctx.BufferBarrier2Explicit(
                cmdBuf.CmdBuffer,
                stagingBuffer!,
                VkPipelineStageFlags2.Transfer,
                VkPipelineStageFlags2.Host,
                VkAccessFlags2.TransferWrite,
                VkAccessFlags2.HostRead,
                desc.Offset,
                desc.Size
            );

            Submit(cmdBuf, desc);

            WaitAndReset();

            if (!stagingBuffer.IsCoherentMemory)
            {
                stagingBuffer.InvalidateMappedMemory(desc.Offset, desc.Size);
            }

            // 3. Copy data from staging buffer into data
            NativeHelper.MemoryCopy(
                outData,
                (nint)(stagingBuffer.MappedPtr + desc.Offset),
                storageSize
            );

            // 4. Transition back to the initial image layout
            var cmdBuf2 = _ctx.UploadImmediate!.Acquire();

            _ctx.ImageMemoryBarrier2(
                cmdBuf2.CmdBuffer,
                image.Image,
                new StageAccess2
                {
                    Stage = VkPipelineStageFlags2.Transfer,
                    Access = VkAccessFlags2.TransferRead,
                },
                new StageAccess2
                {
                    Stage = VkPipelineStageFlags2.TopOfPipe,
                    Access = VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite,
                },
                VK.VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,
                image.ImageLayout,
                range
            );

            _ctx.UploadImmediate!.Wait(_ctx.UploadImmediate!.Submit(cmdBuf2));
            return ResultCode.Ok;
        }
    }

    /// <summary>
    /// Takes a free region, which may be smaller than requested. May replace the staging buffer.
    /// </summary>
    /// <returns>An empty region if there is no staging buffer because creating it failed.</returns>
    public MemoryRegionDesc GetNextFreeOffset(uint32_t size)
    {
        uint32_t requestedAlignedSize = Alignment.GetAlignedSize(size, KStagingBufferAlignment);

        EnsureStagingBufferSize(requestedAlignedSize);
        if (_stagingBuffer.Empty)
        {
            return default;
        }

        HxDebug.Assert(_regions.Count > 0);

        if (_regions.Count > 1)
        {
            size_t write = 0;
            bool curReady = _ctx.UploadImmediate!.IsReady(_regions[0].Handle);
            for (size_t read = 1; read < _regions.Count; ++read)
            {
                ref var cur = ref _regions.At((int)write);
                ref var next = ref _regions.At((int)read);
                bool nextReady = _ctx.UploadImmediate!.IsReady(next.Handle);
                if (curReady && nextReady && cur.Offset + cur.Size == next.Offset)
                {
                    cur.Size += next.Size;
                    cur.Handle = new SubmitHandle(); // the merged region is free, so `curReady` stays true
                }
                else
                {
                    _regions[(int)++write] = next;
                    curReady = nextReady;
                }
            }
            _regions.Resize((int)write + 1);
        }

        // if we can't find an available region that is big enough to store requestedAlignedSize, return whatever we could find, which will be
        // stored in bestNextIt
        int bestNextRegion = _regions.Count - 1;
        uint32_t unusedSize = 0;
        uint32_t unusedOffset = 0;
        for (int i = 0; i < _regions.Count; ++i)
        {
            ref var region = ref _regions.At(i);
            if (_ctx.UploadImmediate!.IsReady(region.Handle))
            {
                // This region is free, but is it big enough?
                if (region.Size >= requestedAlignedSize)
                {
                    // It is big enough!
                    unusedSize = region.Size - requestedAlignedSize;
                    unusedOffset = region.Offset + requestedAlignedSize;

                    // Return this region and add the remaining unused size to the regions_ deque
                    using var scope = new Scope(() =>
                    {
                        _regions.RemoveAt(i);
                        if (unusedSize > 0)
                        {
                            InsertRegion(
                                new MemoryRegionDesc
                                {
                                    Offset = unusedOffset,
                                    Size = unusedSize,
                                    Handle = new SubmitHandle(),
                                }
                            );
                        }
                    });

                    return new MemoryRegionDesc
                    {
                        Offset = region.Offset,
                        Size = requestedAlignedSize,
                        Handle = new SubmitHandle(),
                    };
                }
                // cache the largest available region that isn't as big as the one we're looking for
                if (
                    bestNextRegion == _regions.Count - 1
                    || region.Size > _regions[bestNextRegion].Size
                )
                {
                    bestNextRegion = i;
                }
            }
        }

        // we found a region that is available that is smaller than the requested size. It's the best we can do
        if (
            bestNextRegion != _regions.Count
            && _ctx.UploadImmediate!.IsReady(_regions[bestNextRegion].Handle)
        )
        {
            var region = _regions[bestNextRegion];
            using var scope = new Scope(() =>
            {
                _regions.RemoveAt(bestNextRegion);
            });

            return region;
        }

        // nothing was available. Let's wait for the entire staging buffer to become free
        WaitAndReset();

        // waitAndReset() adds a region that spans the entire buffer. Since we'll be using part of it, we need to replace it with a used block and
        // an unused portion
        _regions.Clear();

        // store the unused size in the deque first...
        unusedSize =
            _stagingBufferSize > requestedAlignedSize
                ? _stagingBufferSize - requestedAlignedSize
                : 0;

        if (unusedSize > 0)
        {
            unusedOffset = _stagingBufferSize - unusedSize;
            _regions.Insert(
                0,
                new MemoryRegionDesc
                {
                    Offset = unusedOffset,
                    Size = unusedSize,
                    Handle = new SubmitHandle(),
                }
            );
        }

        // ...and then return the smallest free region that can hold the requested size
        return new MemoryRegionDesc
        {
            Offset = 0,
            Size = _stagingBufferSize - unusedSize,
            Handle = new SubmitHandle(),
        };
    }

    public void EnsureStagingBufferSize(uint32_t sizeNeeded)
    {
        uint32_t alignedSize = Math.Max(
            Alignment.GetAlignedSize(sizeNeeded, KStagingBufferAlignment),
            KMinBufferSize
        );

        sizeNeeded = alignedSize < _maxBufferSize ? alignedSize : _maxBufferSize;

        if (!_stagingBuffer.Empty)
        {
            bool isEnoughSize = sizeNeeded <= _stagingBufferSize;
            bool isMaxSize = _stagingBufferSize == _maxBufferSize;

            if (isEnoughSize || isMaxSize)
            {
                return;
            }
        }

        WaitAndReset();

        // Deallocate the previous staging buffer. Only the uploads just waited for used it, so it is freed
        // right away: some architectures limit the size of all device and host visible buffers. Waiting
        // for the render submits here instead could deadlock with a thread that is recording a frame.
        _ctx.BuffersPool.Get(_stagingBuffer.Handle)?.DisposeImmediately();
        _stagingBuffer.Dispose();
        _stagingBuffer = BufferResource.Null;

        _stagingBufferSize = sizeNeeded;

        string debugName = $"Buffer: staging buffer {_stagingBufferCounter++}";
        var ret = _ctx.CreateBuffer(
            _stagingBufferSize,
            VK.VK_BUFFER_USAGE_TRANSFER_SRC_BIT | VK.VK_BUFFER_USAGE_TRANSFER_DST_BIT,
            VK.VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT,
            out var newBuf,
            debugName
        );
        if (ret.HasError())
        {
            _logger.LogError(
                "Failed to create staging buffer of size {SIZE} bytes.",
                _stagingBufferSize
            );
            // The next transfer tries again
            _stagingBufferError = ret;
            _stagingBufferSize = 0;
            _regions.Clear();
            return;
        }

        _stagingBuffer = new(_ctx, newBuf);
        HxDebug.Assert(_stagingBuffer.Valid);

        _regions.Clear();
        _regions.Add(new MemoryRegionDesc() { Offset = 0, Size = _stagingBufferSize });
    }

    public void WaitAndReset()
    {
        foreach (var r in _regions)
        {
            // Free regions have no handle
            if (!r.Handle.Empty)
            {
                _ctx.UploadImmediate!.Wait(r.Handle);
            }
        }

        _regions.Clear();
        _regions.Add(new MemoryRegionDesc(0, _stagingBufferSize));
    }

    /// <summary>
    /// Acquires a command buffer that uses a reserved region. The region is free again if that fails.
    /// </summary>
    private CommandBuffer Acquire(in MemoryRegionDesc region)
    {
        try
        {
            return _ctx.UploadImmediate!.Acquire();
        }
        catch
        {
            InsertRegion(region);
            throw;
        }
    }

    /// <summary>
    /// Submits a command buffer that uses a reserved region. The region is free once it completed, or
    /// right away if nothing was submitted.
    /// </summary>
    private void Submit(CommandBuffer cmdBuf, MemoryRegionDesc region)
    {
        region.Handle = new SubmitHandle();
        try
        {
            region.Handle = _ctx.UploadImmediate!.Submit(cmdBuf);
        }
        finally
        {
            InsertRegion(region);
        }
    }

    private void InsertRegion(MemoryRegionDesc region)
    {
        // keep regions_ sorted by offset so adjacent free regions can be merged
        for (int i = 0; i < _regions.Count; i++)
        {
            ref var r = ref _regions.At(i);
            if (r.Offset < region.Offset)
            {
                continue;
            }
            _regions.Insert(i, region);
            return;
        }
        _regions.Add(region);
    }

    #region Dispose
    private bool _disposedValue;

    private void Dispose(bool disposing)
    {
        if (!_disposedValue)
        {
            if (disposing)
            {
                _stagingBuffer.Dispose();
                _stagingBuffer = BufferResource.Null;
            }

            // TODO: free unmanaged resources (unmanaged objects) and override finalizer
            // TODO: set large fields to null
            _disposedValue = true;
        }
    }

    // // TODO: override finalizer only if 'Dispose(bool disposing)' has code to free unmanaged resources
    // ~VulkanStagingDevice()
    // {
    //     // Do not change this code. Put cleanup code in 'Dispose(bool disposing)' method
    //     Dispose(disposing: false);
    // }

    public void Dispose()
    {
        // Do not change this code. Put cleanup code in 'Dispose(bool disposing)' method
        Dispose(disposing: true);
    }
    #endregion
};
