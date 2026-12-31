namespace HelixToolkit.Nex.Graphics.Vulkan;

internal sealed partial class VulkanContext : Initializable, IContext
{
    #region IContext implementation

    public bool SupportsSubpass => SupportsDynamicLocalRead;

    public SubmitTimeline SubmitTimeline => _submitTimeline;

    public AsyncUploadHandle<BufferHandle> UploadAsync<T>(
        in BufferHandle handle,
        size_t offset,
        T[] data,
        size_t count
    )
        where T : unmanaged
    {
        if (data.Length < count)
            return AsyncUploadHandle<BufferHandle>.CreateCompleted(
                ResultCode.ArgumentOutOfRange,
                handle
            );

        if (count == 0)
            return AsyncUploadHandle<BufferHandle>.CreateCompleted(ResultCode.Ok, handle);

        if (_transferQueue is null)
        {
            // Fallback to synchronous upload
            unsafe
            {
                using var ptr = data.Pin();
                var result = Upload(
                    handle,
                    offset,
                    (nint)ptr.Pointer,
                    count * NativeHelper.SizeOf<T>()
                );
                return AsyncUploadHandle<BufferHandle>.CreateCompleted(result, handle);
            }
        }

        return _transferQueue.EnqueueBufferUpload(handle, offset, data, count);
    }

    public AsyncUploadHandle<TextureHandle> UploadAsync<T>(
        in TextureHandle handle,
        TextureRangeDesc range,
        T[] data,
        size_t count
    )
        where T : unmanaged
    {
        if (data.Length < count)
            return AsyncUploadHandle<TextureHandle>.CreateCompleted(
                ResultCode.ArgumentOutOfRange,
                handle
            );

        if (count == 0)
            return AsyncUploadHandle<TextureHandle>.CreateCompleted(ResultCode.Ok, handle);

        if (_transferQueue is null)
        {
            // Fallback to synchronous upload
            unsafe
            {
                using var ptr = data.Pin();
                var result = Upload(
                    handle,
                    range,
                    (nint)ptr.Pointer,
                    count * NativeHelper.SizeOf<T>()
                );
                return AsyncUploadHandle<TextureHandle>.CreateCompleted(result, handle);
            }
        }

        return _transferQueue.EnqueueTextureUpload(handle, range, data, count);
    }

    public ResultCode Upload(in BufferHandle handle, size_t offset, nint data, size_t size)
    {
        if (data.IsNull())
        {
            return ResultCode.ArgumentNull;
        }

        HxDebug.Assert(size > 0, "Data size should be non-zero");

        using var t = _tracer.BeginScope("UploadBuffer", nameof(IContext));
        var buf = BuffersPool.Get(handle);

        if (buf is null)
        {
            _logger.LogError("Buffer handle is invalid for upload: {HANDLE}", handle.ToString());
            return ResultCode.RuntimeError;
        }

        if (!buf.Valid)
        {
            _logger.LogError("Buffer handle is invalid for upload: {HANDLE}", handle.ToString());
            return ResultCode.RuntimeError;
        }

        if ((uint64_t)offset + size > buf.BufferSize)
        {
            _logger.LogError(
                "Buffer upload out of range: offset {OFFSET}, size {SIZE}, buffer size {BUFFER_SIZE}",
                offset,
                size,
                buf.BufferSize
            );
            return ResultCode.ArgumentOutOfRange;
        }

        return StagingDevice!.BufferSubData(buf, offset, size, data);
    }

    public ResultCode Upload(
        in TextureHandle handle,
        TextureRangeDesc range,
        nint data,
        size_t dataSize
    )
    {
        if (data.IsNull() || dataSize == 0)
        {
            _logger.LogError("Data pointer is null for texture upload");
            return ResultCode.ArgumentNull;
        }
        using var t = _tracer.BeginScope("UploadTexture", nameof(IContext));
        var texture = TexturesPool.Get(handle);

        if (texture is null)
        {
            _logger.LogError("Texture handle is invalid for upload: {HANDLE}", handle.ToString());
            return ResultCode.RuntimeError;
        }

        var result = HxVkUtils.ValidateRange(texture.Extent, texture.NumLevels, range);

        if (result.HasError())
        {
            return result;
        }

        uint32_t numLayers = Math.Max(range.NumLayers, 1u);

        VkFormat vkFormat = texture.ImageFormat;

        if (texture.ImageType == VK.VK_IMAGE_TYPE_3D)
        {
            return StagingDevice!.ImageData3D(
                texture,
                new VkOffset3D(range.Offset.X, range.Offset.Y, range.Offset.Z),
                new VkExtent3D(
                    range.Dimensions.Width,
                    range.Dimensions.Height,
                    range.Dimensions.Depth
                ),
                range.MipLevel,
                Math.Max(range.NumMipLevels, 1u),
                vkFormat,
                data,
                dataSize
            );
        }
        else
        {
            VkRect2D imageRegion = new()
            {
                offset = { x = range.Offset.X, y = range.Offset.Y },
                extent = { width = range.Dimensions.Width, height = range.Dimensions.Height },
            };
            return StagingDevice!.ImageData2D(
                texture,
                imageRegion,
                range.MipLevel,
                range.NumMipLevels,
                range.Layer,
                numLayers,
                vkFormat,
                data,
                dataSize
            );
        }
    }

    public ResultCode Download(in BufferHandle handle, nint data, uint size, uint offset)
    {
        if (data.IsNull())
        {
            _logger.LogError("Data pointer is null for buffer download");
            return ResultCode.ArgumentNull;
        }

        HxDebug.Assert(size > 0, "Data size should be non-zero");
        using var t = _tracer.BeginScope("DownloadBuffer", nameof(IContext));
        var buf = BuffersPool.Get(handle);

        if (buf is null)
        {
            _logger.LogError("Buffer handle is invalid for download: {HANDLE}", handle.ToString());
            return ResultCode.RuntimeError;
        }

        if (!buf.Valid)
        {
            return ResultCode.RuntimeError;
        }

        if ((uint64_t)offset + size > buf.BufferSize)
        {
            _logger.LogError(
                "Buffer download out of range: offset {OFFSET}, size {SIZE}, buffer size {BUFFER_SIZE}",
                offset,
                size,
                buf.BufferSize
            );
            return ResultCode.ArgumentOutOfRange;
        }

        return StagingDevice!.GetBufferData(buf, offset, data, size);
    }

    public ResultCode Download(
        in TextureHandle handle,
        TextureRangeDesc range,
        nint outData,
        size_t dataSize
    )
    {
        if (outData.IsNull() || dataSize == 0)
        {
            return ResultCode.ArgumentError;
        }
        using var t = _tracer.BeginScope("DownloadTexture", nameof(IContext));
        var texture = TexturesPool.Get(handle);

        HxDebug.Assert(texture is not null);

        if (texture is null)
        {
            return ResultCode.RuntimeError;
        }

        var result = HxVkUtils.ValidateRange(texture.Extent, texture.NumLevels, range);

        return result.HasError()
            ? result
            : StagingDevice!.GetImageData(
                texture,
                new VkOffset3D(range.Offset.X, range.Offset.Y, range.Offset.Z),
                new VkExtent3D(
                    range.Dimensions.Width,
                    range.Dimensions.Height,
                    range.Dimensions.Depth
                ),
                new VkImageSubresourceRange
                {
                    aspectMask = texture.GetImageAspectFlags(),
                    baseMipLevel = range.MipLevel,
                    levelCount = range.NumMipLevels,
                    baseArrayLayer = range.Layer,
                    layerCount = range.NumLayers,
                },
                texture.ImageFormat,
                outData,
                dataSize
            );
    }

    public ICommandBuffer AcquireCommandBuffer()
    {
        HxDebug.Assert(
            _currentCommandBuffer == null,
            "Cannot acquire more than 1 command buffer simultaneously"
        );
        if (Immediate == null)
        {
            throw new InvalidOperationException("Graphics context not properly initialized");
        }
        if (
            RuntimeInformation.OSArchitecture == Architecture.Arm64
            && RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
        )
        {
            // a temporary workaround for Windows on Snapdragon
            WaitDeviceIdle();
        }
        return Immediate!.Acquire();
    }

    public void Discard(ICommandBuffer commandBuffer)
    {
        if (commandBuffer is not CommandBuffer vkCmdBuffer || vkCmdBuffer.IsSecondary)
        {
            throw new ArgumentException(
                "CommandBuffer must be a primary Vulkan CommandBuffer",
                nameof(commandBuffer)
            );
        }
        if (Immediate is null || !Immediate.IsRecordedByCurrentThread(vkCmdBuffer))
        {
            return;
        }
        Immediate.Discard(vkCmdBuffer);
        _currentCommandBuffer = null;
    }

    public ICommandBuffer CreateSecondaryCommandBuffer()
    {
        HxDebug.Assert(Immediate != null, "Immediate commands not initialized");

        if (Immediate == null)
        {
            throw new InvalidOperationException("Graphics context not properly initialized");
        }

        return Immediate.CreateSecondaryBuffer();
    }

    public ResultCode CreateComputePipeline(
        ComputePipelineDesc desc,
        out ComputePipelineResource computePipeline
    )
    {
        computePipeline = ComputePipelineResource.Null;
        if (!desc.ComputeShader.Valid)
        {
            _logger.LogError("Missing compute shader");
            return ResultCode.ArgumentError;
        }

        ComputePipelineState cps = new(this, desc);

        if (desc.SpecInfo.Data != null && desc.SpecInfo.Data.Length > 0)
        {
            // copy into a local storage
            cps.SpecConstantDataStorage = new byte[desc.SpecInfo.Data.Length];
            Array.Copy(desc.SpecInfo.Data, cps.SpecConstantDataStorage, desc.SpecInfo.Data.Length);
            cps.Desc.SpecInfo.Data = cps.SpecConstantDataStorage;
        }
        var handle = ComputePipelinesPool.Create(cps);
        if (handle == ComputePipelineHandle.Null)
        {
            _logger.LogError("Failed to create compute pipeline state");
            return ResultCode.RuntimeError;
        }
        computePipeline = new ComputePipelineResource(this, handle);
        return ResultCode.Ok;
    }

    public ResultCode CreateQueryPool(
        uint numQueries,
        out QueryPoolResource queryPool,
        string? debugName
    )
    {
        unsafe
        {
            VkQueryPoolCreateInfo createInfo = new()
            {
                flags = 0,
                queryType = VK.VK_QUERY_TYPE_TIMESTAMP,
                queryCount = numQueries,
                pipelineStatistics = 0,
            };

            VkQueryPool pool = VkQueryPool.Null;
            DeviceApi.vkCreateQueryPool(&createInfo, null, &pool).CheckResult();

            if (!string.IsNullOrEmpty(debugName))
            {
                this.SetDebugObjectName(
                    VK.VK_OBJECT_TYPE_QUERY_POOL,
                    (nuint)pool,
                    $"[Vk.QueryPool]: {debugName}"
                );
            }

            var handle = QueriesPool.Create(new(this, pool));

            if (handle == QueryPoolHandle.Null)
            {
                _logger.LogError("Failed to create query pool state");
                queryPool = QueryPoolResource.Null;
                return ResultCode.RuntimeError;
            }
            queryPool = new QueryPoolResource(this, handle);
            return ResultCode.Ok;
        }
    }

    public ResultCode CreateRenderPipeline(
        RenderPipelineDesc desc,
        out RenderPipelineResource renderPipeline
    )
    {
        bool hasColorAttachments = desc.GetNumColorAttachments() > 0;
        bool hasDepthAttachment = desc.DepthFormat != Format.Invalid;
        bool hasAnyAttachments = hasColorAttachments || hasDepthAttachment;
        renderPipeline = RenderPipelineResource.Null;
        if (!hasAnyAttachments)
        {
            _logger.LogError("Need at least one attachment");
            return ResultCode.ArgumentError;
        }
        VkShaderStageFlags stageFlags = VkShaderStageFlags.None;
        if (desc.MeshShader.Valid)
        {
            if (desc.VertexInput.AttributeCount() > 0 || desc.VertexInput.BindingCount() > 0)
            {
                _logger.LogError(
                    "CreateRenderPipeline failed. Cannot have vertexInput with mesh shaders"
                );
                return ResultCode.ArgumentError;
            }
            if (desc.VertexShader.Valid)
            {
                _logger.LogError(
                    "CreateRenderPipeline failed. Cannot have both vertex and mesh shaders"
                );
                return ResultCode.ArgumentError;
            }
            if (desc.TessControlShader.Valid || desc.TessEvalShader.Valid)
            {
                _logger.LogError(
                    "CreateRenderPipeline failed. Cannot have both tessellation and mesh shaders"
                );
                return ResultCode.ArgumentError;
            }
            if (desc.GeometryShader.Valid)
            {
                _logger.LogError(
                    "CreateRenderPipeline failed. Cannot have both geometry and mesh shaders"
                );
                return ResultCode.ArgumentError;
            }
        }
        else
        {
            if (!desc.VertexShader.Valid)
            {
                _logger.LogError("Missing vertex shader");
                return ResultCode.ArgumentError;
            }
        }

        if (desc.VertexShader.Valid)
        {
            stageFlags |= VkShaderStageFlags.Vertex;
        }

        if (desc.TessControlShader.Valid)
        {
            stageFlags |= VkShaderStageFlags.TessellationControl;
        }

        if (desc.TessEvalShader.Valid)
        {
            stageFlags |= VkShaderStageFlags.TessellationEvaluation;
        }

        if (desc.GeometryShader.Valid)
        {
            stageFlags |= VkShaderStageFlags.Geometry;
        }

        if (desc.FragmentShader.Valid)
        {
            stageFlags |= VkShaderStageFlags.Fragment;
        }

        RenderPipelineState rps = new(this, desc, stageFlags);

        // Iterate and cache vertex input bindings and attributes
        ref var vstate = ref rps.Desc.VertexInput;
        unsafe
        {
            var bufferAlreadyBound = stackalloc bool[(int)VertexInput.MAX_VERTEX_BINDINGS];

            rps.NumAttributes = vstate.AttributeCount();

            for (uint32_t i = 0; i != rps.NumAttributes; i++)
            {
                ref var attr = ref vstate.Attributes[i];

                rps.VkAttributes[i] = new()
                {
                    location = attr.Location,
                    binding = attr.Binding,
                    format = attr.Format.ToVk(),
                    offset = (uint32_t)attr.Offset,
                };

                if (!bufferAlreadyBound[attr.Binding])
                {
                    bufferAlreadyBound[attr.Binding] = true;
                    rps.VkBindings[rps.NumBindings++] = new()
                    {
                        binding = attr.Binding,
                        stride = vstate.Bindings[attr.Binding].Stride,
                        inputRate = vstate.Bindings[attr.Binding].InputRate.ToVk(),
                    };
                }
            }

            if (desc.SpecInfo.Data.Length > 0)
            {
                // copy into a local storage
                rps.SpecConstantDataStorage = new byte[desc.SpecInfo.Data.Length];
                Array.Copy(
                    desc.SpecInfo.Data,
                    rps.SpecConstantDataStorage,
                    desc.SpecInfo.Data.Length
                );
                rps.Desc.SpecInfo.Data = rps.SpecConstantDataStorage;
            }

            var handle = RenderPipelinesPool.Create(rps);
            if (handle == RenderPipelineHandle.Null)
            {
                _logger.LogError("Failed to create render pipeline state");
                return ResultCode.RuntimeError;
            }
            renderPipeline = new RenderPipelineResource(this, handle);
        }
        return ResultCode.Ok;
    }

    public ResultCode CreateSampler(SamplerStateDesc desc, out SamplerResource sampler)
    {
        sampler = SamplerResource.Null;

        VkSamplerCreateInfo info = desc.ToVkSamplerCreateInfo(
            GetVkPhysicalDeviceProperties().limits
        );

        var ret = CreateSampler(info, Format.Invalid, out var handle, desc.DebugName);

        if (ret != ResultCode.Ok)
        {
            _logger.LogError("Cannot create Sampler");
            return ret;
        }

        sampler = new SamplerResource(this, handle);
        return ResultCode.Ok;
    }

    public ResultCode CreateShaderModule(
        ShaderModuleDesc desc,
        out ShaderModuleResource shaderModule
    )
    {
        shaderModule = ShaderModuleResource.Null;
        if (
            (desc.Data.IsNull() && desc.GlslSource.Length == 0)
            || (!desc.Data.IsNull() && desc.DataSize == 0)
        )
        {
            _logger.LogError("Shader module data is null or size is zero");
            return ResultCode.ArgumentNull;
        }
        ResultCode result;
        ShaderModuleState sm;
        switch (desc.DataType)
        {
            case ShaderDataType.Spirv:
                result = this.CreateShaderModuleFromSPIRV(
                    desc.Data,
                    desc.DataSize,
                    out sm,
                    desc.DebugName
                );
                break;
            case ShaderDataType.Glsl:
                result = this.CreateShaderModuleFromGLSL(
                    desc.Stage,
                    desc.GlslSource,
                    desc.Defines,
                    GetVkPhysicalDeviceProperties().limits,
                    out sm,
                    desc.DebugName
                );
                break;
            default:
                HxDebug.Assert(false, $"Unsupported shader data type: {desc.DataType}");
                _logger.LogError("Unsupported shader data type: {TYPE}", desc.DataType);
                return ResultCode.NotSupported;
        }

        if (result.HasError())
        {
            return ResultCode.CompileError;
        }
        shaderModule = new(this, ShaderModulesPool.Create(sm));
        return ResultCode.Ok;
    }

    public ResultCode CreateTexture(
        TextureDesc requestedDesc,
        out TextureResource texture,
        string? debugName
    )
    {
        texture = TextureResource.Null;
        TextureDesc desc = requestedDesc;

        var getClosestDepthStencilFormat = new Func<Format, VkFormat>(
            (desiredFormat) =>
            {
                // Get a list of compatible depth formats for a given desired format.
                // The list will contain depth format that are ordered from most to least closest
                var compatibleDepthStencilFormatList =
                    desiredFormat.GetCompatibleDepthStencilFormats();

                // check if any of the format in compatible list is supported
                foreach (var format in compatibleDepthStencilFormatList)
                {
                    if (_deviceDepthFormats.Contains(format))
                    {
                        return format;
                    }
                }

                // no matching found, choose the first supported format
                return !_deviceDepthFormats.Empty
                    ? _deviceDepthFormats[0]
                    : VK.VK_FORMAT_D24_UNORM_S8_UINT;
            }
        );
        VkFormat vkFormat = desc.Format.IsDepthOrStencilFormat()
            ? getClosestDepthStencilFormat(desc.Format)
            : desc.Format.ToVk();

        HxDebug.Assert(vkFormat != VK.VK_FORMAT_UNDEFINED, "Invalid VkFormat value");

        TextureType type = desc.Type;
        if (
            !(
                type == TextureType.Texture2D
                || type == TextureType.TextureCube
                || type == TextureType.Texture3D
            )
        )
        {
            HxDebug.Assert(false, "Only 2D, 3D and Cube textures are supported");
            _logger.LogError(
                "Only 2D, 3D and Cube textures are supported. Current format: {FORMAT}",
                type
            );
            return ResultCode.NotSupported;
        }

        if (desc.NumMipLevels == 0)
        {
            HxDebug.Assert(false, "The number of mip levels specified must be greater than 0");
            _logger.LogWarning(
                "The number of mip levels specified must be greater than 0 but is {LEVELS}",
                desc.NumMipLevels
            );
            desc.NumMipLevels = 1;
        }

        if (desc.NumSamples > 1 && desc.NumMipLevels != 1)
        {
            HxDebug.Assert(false, "The number of mip levels for multisampled images should be 1");
            _logger.LogError(
                "The number of mip levels for multisampled images should be 1 but is {LEVELS}",
                desc.NumMipLevels
            );
            return ResultCode.ArgumentError;
        }

        if (desc.NumSamples > 1 && type == TextureType.Texture3D)
        {
            HxDebug.Assert(false, "Multisampled 3D images are not supported");
            _logger.LogError(
                "Multisampled 3D images are not supported. Current format: {FORMAT}",
                type
            );
            return ResultCode.NotSupported;
        }

        uint32_t maxMipLevels = HxVkUtils.CalcNumMipLevels(
            desc.Dimensions.Width,
            desc.Dimensions.Height,
            type == TextureType.Texture3D ? desc.Dimensions.Depth : 1
        );
        if (desc.NumMipLevels > maxMipLevels)
        {
            HxDebug.Assert(
                false,
                $"The number of specified mip-levels is greater than the maximum possible number of mip-levels."
            );
            _logger.LogError(
                "The number of specified mip-levels is greater than the maximum possible number of mip-levels. Current: {LEVELS} Max: {MAX_LEVELS}",
                desc.NumMipLevels,
                maxMipLevels
            );
            return ResultCode.ArgumentError;
        }

        if (desc.Usage == 0)
        {
            HxDebug.Assert(false, "Texture usage flags are not set");
            desc.Usage = TextureUsageBits.Sampled;
        }

        /* Use staging device to transfer data into the image when the storage is private to the device */
        VkImageUsageFlags usageFlags =
            (desc.Storage == StorageType.Device) ? VK.VK_IMAGE_USAGE_TRANSFER_DST_BIT : 0;

        if (desc.Usage.HasAllFlags(TextureUsageBits.Sampled))
        {
            usageFlags |= VK.VK_IMAGE_USAGE_SAMPLED_BIT;
        }
        if (desc.Usage.HasAllFlags(TextureUsageBits.Storage))
        {
            if (desc.Format.IsDepthOrStencilFormat())
            {
                HxDebug.Assert(
                    false,
                    "Depth stencil buffer cannot have TextureUsageBits.Storage as usage."
                );
                _logger.LogError(
                    "Depth stencil buffer cannot have TextureUsageBits.Storage as usage."
                );
                return ResultCode.ArgumentError;
            }
            HxDebug.Assert(desc.NumSamples <= 1, "Storage images cannot be multisampled");
            usageFlags |= VK.VK_IMAGE_USAGE_STORAGE_BIT;
        }
        if (desc.Usage.HasAllFlags(TextureUsageBits.Attachment))
        {
            usageFlags |= desc.Format.IsDepthOrStencilFormat()
                ? VK.VK_IMAGE_USAGE_DEPTH_STENCIL_ATTACHMENT_BIT
                : VK.VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT;
            if (desc.Storage == StorageType.Memoryless)
            {
                usageFlags |= VK.VK_IMAGE_USAGE_TRANSIENT_ATTACHMENT_BIT;
            }
        }

        if (desc.Storage != StorageType.Memoryless)
        {
            // For now, always set this flag so we can read it back
            usageFlags |= VK.VK_IMAGE_USAGE_TRANSFER_SRC_BIT;
        }
        if (desc.Usage.HasAllFlags(TextureUsageBits.InputAttachment))
        {
            usageFlags |= VK.VK_IMAGE_USAGE_INPUT_ATTACHMENT_BIT;
        }
        HxDebug.Assert(usageFlags != 0, "Invalid usage flags");

        VkMemoryPropertyFlags memFlags = desc.Storage.ToVkMemoryPropertyFlags();

        VkImageCreateFlags vkCreateFlags = 0;
        VkImageViewType vkImageViewType;
        VkImageType vkImageType;
        VkSampleCountFlags vkSamples = VkSampleCountFlags.Count1;
        uint32_t numLayers = desc.NumLayers;
        switch (desc.Type)
        {
            case TextureType.Texture2D:
                vkImageViewType =
                    numLayers > 1 ? VK.VK_IMAGE_VIEW_TYPE_2D_ARRAY : VK.VK_IMAGE_VIEW_TYPE_2D;
                vkImageType = VK.VK_IMAGE_TYPE_2D;
                vkSamples = HxVkUtils.GetVulkanSampleCountFlags(
                    desc.NumSamples,
                    GetFramebufferMSAABitMaskVK()
                );
                break;
            case TextureType.Texture3D:
                vkImageViewType = VK.VK_IMAGE_VIEW_TYPE_3D;
                vkImageType = VK.VK_IMAGE_TYPE_3D;
                break;
            case TextureType.TextureCube:
                if (numLayers > 1 && !_vkFeatures10.features.imageCubeArray)
                {
                    _logger.LogError("Arrays of cubemaps are not supported by this device.");
                    return ResultCode.NotSupported;
                }
                vkImageViewType =
                    numLayers > 1 ? VK.VK_IMAGE_VIEW_TYPE_CUBE_ARRAY : VK.VK_IMAGE_VIEW_TYPE_CUBE;
                vkImageType = VK.VK_IMAGE_TYPE_2D;
                vkCreateFlags = VK.VK_IMAGE_CREATE_CUBE_COMPATIBLE_BIT;
                numLayers *= 6; // each cube face is a layer
                break;
            default:
                HxDebug.Assert(false, "Code should NOT be reached");
                _logger.LogError("Unsupported texture type: {TYPE}", desc.Type);
                return ResultCode.NotSupported;
        }

        VkExtent3D vkExtent = new(
            desc.Dimensions.Width,
            desc.Dimensions.Height,
            desc.Dimensions.Depth
        );

        uint32_t numLevels = desc.NumMipLevels;

        if (
            !(
                HxVkUtils.ValidateImageLimits(
                    vkImageType,
                    vkSamples,
                    vkExtent,
                    GetVkPhysicalDeviceProperties().limits,
                    out var result
                )
            )
        )
        {
            return result;
        }

        HxDebug.Assert(numLevels > 0, "The image must contain at least one mip-level");
        HxDebug.Assert(numLayers > 0, "The image must contain at least one layer");
        HxDebug.Assert(vkSamples > 0, "The image must contain at least one sample");
        HxDebug.Assert(vkExtent.width > 0);
        HxDebug.Assert(vkExtent.height > 0);
        HxDebug.Assert(vkExtent.depth > 0);

        VulkanImage image = new(
            this,
            usageFlags,
            vkExtent,
            vkImageType,
            vkFormat,
            vkSamples,
            numLevels,
            numLayers,
            vkFormat.IsDepthFormat(),
            vkFormat.IsStencilFormat(),
            debugName
        );
        VkComponentMapping mapping = new()
        {
            r = desc.Components.R.ToVk(),
            g = desc.Components.G.ToVk(),
            b = desc.Components.B.ToVk(),
            a = desc.Components.A.ToVk(),
        };

        uint32_t numPlanes = desc.Format.GetNumImagePlanes();
        bool isMultiplanar = numPlanes > 1;
        bool isDisjoint = numPlanes > 1;

        if (isMultiplanar)
        {
            // some constraints for multiplanar image formats
            HxDebug.Assert(vkImageType == VK.VK_IMAGE_TYPE_2D);
            HxDebug.Assert(vkSamples == VK.VK_SAMPLE_COUNT_1_BIT);
            HxDebug.Assert(numLayers == 1);
            HxDebug.Assert(numLevels == 1);
            VkFormatProperties2 props = new();
            unsafe
            {
                InstanceApi.vkGetPhysicalDeviceFormatProperties2(VkPhysicalDevice, vkFormat, &props);
                isDisjoint = props.formatProperties.optimalTilingFeatures.HasAllFlags(
                    VK.VK_FORMAT_FEATURE_DISJOINT_BIT
                );
                if (isDisjoint)
                {
                    vkCreateFlags |= VK.VK_IMAGE_CREATE_DISJOINT_BIT;
                }
            }
            vkCreateFlags |= VK.VK_IMAGE_CREATE_ALIAS_BIT | VK.VK_IMAGE_CREATE_MUTABLE_FORMAT_BIT;
        }

        VkSamplerYcbcrConversionInfo? ycbcrInfo = isMultiplanar
            ? GetOrCreateYcbcrConversionInfo(desc.Format)
            : null;
        if (isMultiplanar && ycbcrInfo is null)
        {
            // Its slot in the descriptor set layout would have no valid sampler
            image.Dispose();
            return ResultCode.NotSupported;
        }
        var ret = image.Create(
            vkCreateFlags,
            memFlags,
            mapping,
            vkImageViewType,
            ycbcrInfo,
            isDisjoint,
            isMultiplanar
        );

        if (ret.HasError())
        {
            HxDebug.Assert(false, "Failed to create image: {ERROR}", ret.ToString());
            _logger.LogError("Failed to create image: {ERROR}", ret.ToString());
            image.Dispose();
            return ret;
        }

        var handle = TexturesPool.Create(image);

        AwaitingCreation = true;

        if (!desc.Data.IsNull())
        {
            HxDebug.Assert(
                desc.Type
                    is TextureType.Texture2D
                        or TextureType.TextureCube
                        or TextureType.Texture3D
            );
            HxDebug.Assert(desc.DataNumMipLevels <= desc.NumMipLevels);
            var initialized = false;
            try
            {
                ResultCode res = Upload(
                    handle,
                    new TextureRangeDesc()
                    {
                        Dimensions = desc.Dimensions,
                        NumLayers = numLayers,
                        NumMipLevels = desc.DataNumMipLevels,
                    },
                    desc.Data,
                    desc.DataSize
                );
                if (res != ResultCode.Ok)
                {
                    return res;
                }
                if (desc.GenerateMipmaps)
                {
                    GenerateMipmap(handle);
                }
                initialized = true;
            }
            finally
            {
                // Also if waiting for the GPU timed out
                if (!initialized)
                {
                    new TextureResource(this, handle).Dispose();
                }
            }
        }

        texture = new TextureResource(this, handle);
        return ResultCode.Ok;
    }

    public ResultCode CreateTextureView(
        in TextureHandle texture,
        TextureViewDesc desc,
        out TextureResource textureView,
        string? debugName
    )
    {
        textureView = TextureResource.Null;
        if (!texture)
        {
            HxDebug.Assert(texture.Valid);
            return ResultCode.ArgumentError;
        }

        // make a copy and make it non-owning
        var image = TexturesPool.Get(texture)?.Clone();
        if (image is null || image == VulkanImage.Null)
        {
            _logger.LogError("Invalid texture handle: {HANDLE}", texture.ToString());
            return ResultCode.ArgumentError;
        }

        image.IsOwningVkImage = false;

        // drop all existing image views - they belong to the base image
        image.ImageViewStorage = new VkImageView();
        foreach (var buf in image.ImageViewForFramebuffer)
        {
            for (int i = 0; i < buf.Length; i++)
            {
                buf[i] = new VkImageView();
            }
        }

        VkImageAspectFlags aspect = 0;
        if (image.IsDepthFormat || image.IsStencilFormat)
        {
            if (image.IsDepthFormat)
            {
                aspect |= VK.VK_IMAGE_ASPECT_DEPTH_BIT;
            }
            else if (image.IsStencilFormat)
            {
                aspect |= VK.VK_IMAGE_ASPECT_STENCIL_BIT;
            }
        }
        else
        {
            aspect = VK.VK_IMAGE_ASPECT_COLOR_BIT;
        }

        var vkImageViewType = VkImageViewType.Image1D;
        switch (desc.Type)
        {
            case TextureType.Texture2D:
                vkImageViewType =
                    desc.NumLayers > 1 ? VK.VK_IMAGE_VIEW_TYPE_2D_ARRAY : VK.VK_IMAGE_VIEW_TYPE_2D;
                break;
            case TextureType.Texture3D:
                vkImageViewType = VkImageViewType.Image3D;
                break;
            case TextureType.TextureCube:
                // Unlike the number of cubes in TextureDesc, a view counts faces
                if (desc.NumLayers == 0 || desc.NumLayers % 6 != 0)
                {
                    _logger.LogError(
                        "A cubemap view needs a multiple of 6 layers but has {LAYERS}.",
                        desc.NumLayers
                    );
                    return ResultCode.ArgumentError;
                }
                if (desc.NumLayers > 6 && !_vkFeatures10.features.imageCubeArray)
                {
                    _logger.LogError("Arrays of cubemaps are not supported by this device.");
                    return ResultCode.NotSupported;
                }
                vkImageViewType =
                    desc.NumLayers > 6
                        ? VK.VK_IMAGE_VIEW_TYPE_CUBE_ARRAY
                        : VK.VK_IMAGE_VIEW_TYPE_CUBE;
                break;
            default:
                HxDebug.Assert(false, "Code should NOT be reached");
                _logger.LogError("Unsupported texture view type {TYPE}", desc.Type);
                return ResultCode.NotSupported;
        }

        VkComponentMapping mapping = new()
        {
            r = desc.Components.R.ToVk(),
            g = desc.Components.G.ToVk(),
            b = desc.Components.B.ToVk(),
            a = desc.Components.A.ToVk(),
        };

        HxDebug.Assert(image.ImageFormat.GetNumImagePlanes() == 1, "Unsupported multiplanar image");

        image.ImageView = image.CreateImageView(
            vkImageViewType,
            image.ImageFormat,
            aspect,
            desc.MipLevel,
            desc.NumMipLevels,
            desc.Layer,
            desc.NumLayers,
            mapping,
            null,
            debugName
        );
        if (image.ImageView == VkImage.Null)
        {
            HxDebug.Assert(false, "Cannot create VkImageView");
            _logger.LogError("Cannot create VkImageView");
            return ResultCode.RuntimeError;
        }

        if (image.UsageFlags.HasAllFlags(VK.VK_IMAGE_USAGE_STORAGE_BIT))
        {
            if (!desc.Components.Identity())
            {
                // use identity swizzle for storage images
                image.ImageViewStorage = image.CreateImageView(
                    vkImageViewType,
                    image.ImageFormat,
                    aspect,
                    desc.MipLevel,
                    desc.NumMipLevels,
                    desc.Layer,
                    desc.NumLayers,
                    new VkComponentMapping(),
                    null,
                    debugName
                );
                HxDebug.Assert(image.ImageViewStorage != VkImageView.Null);
            }
        }

        TextureHandle handle = TexturesPool.Create(image);

        AwaitingCreation = true;

        textureView = new TextureResource(this, handle);
        return ResultCode.Ok;
    }

    public ResultCode CreateBuffer(
        BufferDesc requestedDesc,
        out BufferResource buffer,
        string? debugName
    )
    {
        buffer = new BufferResource();
        BufferDesc desc = requestedDesc;

        if (debugName != null)
            desc.DebugName = debugName;

        if (!UseStaging && (desc.Storage == StorageType.Device))
        {
            desc.Storage = StorageType.HostVisible;
        }

        // Use staging device to transfer data into the buffer when the storage is private to the device
        VkBufferUsageFlags usageFlags =
            (desc.Storage == StorageType.Device)
                ? VK.VK_BUFFER_USAGE_TRANSFER_DST_BIT | VK.VK_BUFFER_USAGE_TRANSFER_SRC_BIT
                : 0;

        if (desc.Usage == BufferUsageBits.None)
        {
            _logger.LogError("Invalid buffer usage");
            return ResultCode.ArgumentError;
        }

        if (desc.Usage.HasAllFlags(BufferUsageBits.Index))
        {
            usageFlags |= VK.VK_BUFFER_USAGE_INDEX_BUFFER_BIT;
        }
        if (desc.Usage.HasAllFlags(BufferUsageBits.Vertex))
        {
            usageFlags |= VK.VK_BUFFER_USAGE_VERTEX_BUFFER_BIT;
        }
        if (desc.Usage.HasAllFlags(BufferUsageBits.Uniform))
        {
            usageFlags |=
                VK.VK_BUFFER_USAGE_UNIFORM_BUFFER_BIT
                | VK.VK_BUFFER_USAGE_TRANSFER_DST_BIT
                | VK.VK_BUFFER_USAGE_SHADER_DEVICE_ADDRESS_BIT;
        }

        if (desc.Usage.HasAllFlags(BufferUsageBits.Storage))
        {
            usageFlags |=
                VK.VK_BUFFER_USAGE_STORAGE_BUFFER_BIT
                | VK.VK_BUFFER_USAGE_TRANSFER_DST_BIT
                | VK.VK_BUFFER_USAGE_SHADER_DEVICE_ADDRESS_BIT
                | VK.VK_BUFFER_USAGE_TRANSFER_SRC_BIT;
        }

        if (desc.Usage.HasAllFlags(BufferUsageBits.Indirect))
        {
            usageFlags |=
                VK.VK_BUFFER_USAGE_INDIRECT_BUFFER_BIT
                | VK.VK_BUFFER_USAGE_SHADER_DEVICE_ADDRESS_BIT;
        }

        if (desc.Usage.HasAllFlags(BufferUsageBits.ShaderBindingTable))
        {
            usageFlags |=
                VK.VK_BUFFER_USAGE_SHADER_BINDING_TABLE_BIT_KHR
                | VK.VK_BUFFER_USAGE_SHADER_DEVICE_ADDRESS_BIT;
        }

        HxDebug.Assert(usageFlags != VkBufferUsageFlags.None, "Invalid buffer usage");

        VkMemoryPropertyFlags memFlags = desc.Storage.ToVkMemoryPropertyFlags();

        var result = CreateBuffer(
            desc.DataSize,
            usageFlags,
            memFlags,
            out var handle,
            desc.DebugName
        );

        if (result != ResultCode.Ok)
        {
            return result;
        }

        if (desc.Data != IntPtr.Zero)
        {
            var uploaded = false;
            try
            {
                result = Upload(handle, 0, desc.Data, desc.DataSize);
                uploaded = result == ResultCode.Ok;
            }
            finally
            {
                // Also if waiting for the GPU timed out
                if (!uploaded)
                {
                    Destroy(handle);
                }
            }
            if (!uploaded)
            {
                return result;
            }
        }

        buffer = new BufferResource(this, handle);
        return ResultCode.Ok;
    }

    public void FlushMappedMemory(in BufferHandle handle, uint offset, uint size)
    {
        var buf = BuffersPool.Get(handle);
        HxDebug.Assert(buf is not null);

        if (buf == null)
        {
            _logger.LogError("Buffer handle is invalid for flush: {HANDLE}", handle.ToString());
            return;
        }

        HxDebug.Assert(buf.Valid);

        buf.FlushMappedMemory(offset, size);
    }

    public ResultCode GetBufferSubData(
        in BufferHandle handle,
        size_t offset,
        size_t size,
        nint data
    )
    {
        var buf = BuffersPool.Get(handle);
        HxDebug.Assert(buf is not null);
        if (buf == null)
        {
            _logger.LogError(
                "Buffer handle is invalid for GetBufferSubData: {HANDLE}",
                handle
            );
            return ResultCode.ArgumentError;
        }
        HxDebug.Assert(buf.Valid);
        return buf.GetBufferSubData(offset, size, data);
    }

    public float GetAspectRatio(in TextureHandle handle)
    {
        if (!handle.Valid)
        {
            return 1.0f;
        }

        var tex = TexturesPool.Get(handle);

        HxDebug.Assert(tex is not null);

        return tex is null ? 1.0f : tex.Extent.width / (float)tex.Extent.height;
    }

    public TextureHandle GetCurrentSwapchainTexture()
    {
        RecreateSwapchainIfNeeded();
        if (!HasSwapchain)
        {
            return TextureHandle.Null;
        }

        TextureHandle tex = Swapchain!.GetCurrentTexture();

        if (tex.Empty && RecreateSwapchainIfNeeded())
        {
            tex = Swapchain!.GetCurrentTexture();
        }

        if (tex.Empty)
        {
            return TextureHandle.Null; // For example while the window is minimized
        }

        HxDebug.Assert(
            TexturesPool.Get(tex)?.ImageFormat != VK.VK_FORMAT_UNDEFINED,
            "Invalid image format"
        );

        return tex;
    }

    public Dimensions GetDimensions(in TextureHandle handle)
    {
        if (!handle)
        {
            return new();
        }

        var tex = TexturesPool.Get(handle);

        HxDebug.Assert(tex is not null);

        return tex is null
            ? new()
            : new()
            {
                Width = tex.Extent.width,
                Height = tex.Extent.height,
                Depth = tex.Extent.depth,
            };
    }

    public Format GetFormat(in TextureHandle handle)
    {
        if (handle.Empty)
        {
            return Format.Invalid;
        }
        var image = TexturesPool.Get(handle);
        if (image is null)
        {
            _logger.LogError("Texture handle is invalid: {HANDLE}", handle.ToString());
            return Format.Invalid;
        }

        return image.ImageFormat.ToFormat();
    }

    public uint32_t GetFramebufferMSAABitMask()
    {
        return (uint32_t)GetFramebufferMSAABitMaskVK();
    }

    public nint GetMappedPtr(in BufferHandle handle)
    {
        var buf = BuffersPool.Get(handle);

        HxDebug.Assert(buf is not null);

        return buf!.IsMapped ? buf.MappedPtr : IntPtr.Zero;
    }

    public uint GetMaxStorageBufferRange()
    {
        return _vkPhysicalDeviceProperties2.properties.limits.maxStorageBufferRange;
    }

    public uint GetMaxImageDimension2D()
    {
        return _vkPhysicalDeviceProperties2.properties.limits.maxImageDimension2D;
    }

    public uint GetNumSwapchainImages()
    {
        return HasSwapchain ? Swapchain!.NumSwapchainImages : 0;
    }

    public bool GetQueryPoolResults(
        in QueryPoolHandle pool,
        uint firstQuery,
        uint queryCount,
        uint dataSize,
        nint outData,
        uint stride
    )
    {
        var vkPool = QueriesPool.Get(pool);
        unsafe
        {
            DeviceApi.vkGetQueryPoolResults(
                    vkPool,
                    firstQuery,
                    queryCount,
                    dataSize,
                    (void*)outData,
                    stride,
                    VK.VK_QUERY_RESULT_WAIT_BIT | VK.VK_QUERY_RESULT_64_BIT
                )
                .CheckResult();
        }
        return true;
    }

    public ColorSpace GetSwapchainColorSpace()
    {
        if (!HasSwapchain)
        {
            return ColorSpace.SRGB_NONLINEAR;
        }

        return Swapchain!.SurfaceFormat.colorSpace.ToColorSpace();
    }

    public uint GetSwapchainCurrentImageIndex()
    {
        if (HasSwapchain)
        {
            // make sure we do not use a stale image
            GetCurrentSwapchainTexture();
        }

        return HasSwapchain ? Swapchain!.CurrentImageIndex : 0;
    }

    public Format GetSwapchainFormat()
    {
        return !HasSwapchain ? Format.Invalid : Swapchain!.SurfaceFormat.format.ToFormat();
    }

    public double GetTimestampPeriodToMs()
    {
        return GetVkPhysicalDeviceProperties().limits.timestampPeriod * 1e-6;
    }

    public ulong GpuAddress(in BufferHandle handle, uint offset)
    {
        HxDebug.Assert(
            (offset & 7) == 0,
            "Buffer offset must be 8 bytes aligned as per GLSL_EXT_buffer_reference spec."
        );

        var buf = BuffersPool.Get(handle);

        HxDebug.Assert(buf && buf!.VkDeviceAddress != 0);

        return buf ? (uint64_t)buf!.VkDeviceAddress + offset : 0u;
    }

    public void RecreateSwapchain(int newWidth, int newHeight)
    {
        HxDebug.Assert(newWidth > 0 && newHeight > 0);
        InitSwapchain((uint)newWidth, (uint)newHeight);
    }

    public SubmitHandle Submit(
        ICommandBuffer commandBuffer,
        in TextureHandle present,
        KeyedMutexSyncInfo syncInfo
    )
    {
        using var t = _tracer.BeginScope(nameof(Submit), nameof(IContext));
        HxDebug.Assert(Immediate != null);
        if (commandBuffer is not CommandBuffer vkCmdBuffer)
        {
            throw new ArgumentException(
                "CommandBuffer must be of type Vulkan CommandBuffer",
                nameof(commandBuffer)
            );
        }

        try
        {
            return SubmitCore(vkCmdBuffer, present, syncInfo);
        }
        catch
        {
            // No effect when the queue submit was reached, which releases the command buffer itself
            Discard(vkCmdBuffer);
            throw;
        }
    }

    private SubmitHandle SubmitCore(
        CommandBuffer vkCmdBuffer,
        in TextureHandle present,
        KeyedMutexSyncInfo syncInfo
    )
    {
        if (present)
        {
            var tex = TexturesPool.Get(present);

            HxDebug.Assert(tex is not null && tex.IsSwapchainImage);
            if (tex is null || !tex.IsSwapchainImage)
            {
                _logger.LogError("Cannot present texture: {HANDLE}", present.ToString());
                Discard(vkCmdBuffer);
                return SubmitHandle.Null;
            }

            vkCmdBuffer.RecordImageLayoutBeforeTransition(tex);
            tex.TransitionLayout(
                vkCmdBuffer.CmdBuffer,
                VK.VK_IMAGE_LAYOUT_PRESENT_SRC_KHR,
                new VkImageSubresourceRange(
                    VK.VK_IMAGE_ASPECT_COLOR_BIT,
                    0,
                    VK.VK_REMAINING_MIP_LEVELS,
                    0,
                    VK.VK_REMAINING_ARRAY_LAYERS
                )
            );
        }

        var shouldPresent = HasSwapchain && present;

        if (shouldPresent)
        {
            // if we a presenting a swapchain image, signal our timeline semaphore
            uint64_t signalValue = Swapchain!.CurrentFrameIndex + Swapchain.NumSwapchainImages;
            // we wait for this value next time we want to acquire this swapchain image
            Swapchain.TimelineWaitValues[Swapchain.CurrentImageIndex] = signalValue;
            Immediate!.SignalSemaphore(TimelineSemaphore, signalValue);
            // Signal the per-image render-complete semaphore for presentation.
            // This decouples the presentation engine's semaphore from the command buffer's semaphore,
            // preventing reuse conflicts when the command buffer is recycled.
            Immediate!.SignalPresentSemaphore(
                Swapchain!.RenderCompleteSemaphore[Swapchain!.CurrentImageIndex]
            );
        }
        unsafe
        {
            switch (syncInfo.SyncType)
            {
                case KeyedMutexSyncType.D3D11SharedFence:
                {
                    if (!HasWin32KeyedMutex)
                    {
                        throw new NotSupportedException(
                            "D3D11 shared-fence synchronization requires VK_KHR_win32_keyed_mutex, "
                                + "which is not enabled on this Vulkan device."
                        );
                    }

                    // VK_KHR_win32_keyed_mutex specifies VkWin32KeyedMutexAcquireReleaseInfoKHR
                    // only for the VkSubmitInfo (vkQueueSubmit) pNext chain, not VkSubmitInfo2.
                    // Always use SubmitV1 so all drivers honor the keyed-mutex acquire/release.
                    ulong acquireKey = syncInfo.AcquireKey;
                    ulong releaseKey = syncInfo.ReleaseKey;
                    VkDeviceMemory acquireSyncMem = new(syncInfo.AcquireSyncHandle);
                    VkDeviceMemory releaseSyncMem = new(syncInfo.ReleaseSyncHandle);
                    // pAcquireTimeouts is uint32_t milliseconds in the Vulkan specification.
                    uint acquireTimeoutMs = syncInfo.Timeout;
                    var info = new VkWin32KeyedMutexAcquireReleaseInfoKHR()
                    {
                        acquireCount = 1,
                        pAcquireKeys = &acquireKey,
                        pAcquireSyncs = &acquireSyncMem,
                        pAcquireTimeouts = &acquireTimeoutMs,
                        releaseCount = 1,
                        pReleaseKeys = &releaseKey,
                        pReleaseSyncs = &releaseSyncMem,
                    };
                    vkCmdBuffer.LastSubmitHandle = Immediate!.SubmitV1(vkCmdBuffer, &info);
                    break;
                }
                case KeyedMutexSyncType.ExternalSemaphore:
                {
                    // Linux external-memory path: serialize the engine write against the compositor
                    // read with exported binary semaphores instead of a keyed mutex. The engine waits
                    // on the compositor's read-finished semaphore before overwriting the shared image,
                    // and signals the render-finished semaphore the compositor waits on before reading.
                    if (syncInfo.WaitSemaphoreHandle != 0)
                    {
                        Immediate!.WaitSemaphore(new VkSemaphore(syncInfo.WaitSemaphoreHandle));
                    }
                    if (syncInfo.SignalSemaphoreHandle != 0)
                    {
                        // Binary semaphore: the signal value is ignored.
                        Immediate!.SignalSemaphore(new VkSemaphore(syncInfo.SignalSemaphoreHandle), 0);
                    }
                    vkCmdBuffer.LastSubmitHandle = Immediate!.Submit(vkCmdBuffer, null);
                    break;
                }
                default:
                    vkCmdBuffer.LastSubmitHandle = Immediate!.Submit(vkCmdBuffer, null);
                    break;
            }
        }

        if (shouldPresent)
        {
            Swapchain!.Present(Swapchain!.RenderCompleteSemaphore[Swapchain!.CurrentImageIndex]);
        }

        ProcessDeferredTasks();

        var handle = vkCmdBuffer.LastSubmitHandle;
        SubmitTimeline.OnSubmitted(handle);

        // reset
        _currentCommandBuffer = null;

        return handle;
    }

    public void GenerateMipmap(in TextureHandle handle, out uint levels)
    {
        using var t = _tracer.BeginScope(nameof(GenerateMipmap), nameof(IContext));
        levels = 0;
        if (handle.Empty)
        {
            return;
        }

        var tex = TexturesPool.Get(handle);

        if (tex is null)
        {
            _logger.LogWarning("Texture {HANDLE} not found in pool", handle);
            return;
        }

        if (tex.NumLevels <= 1)
        {
            return;
        }

        HxDebug.Assert(tex.ImageLayout != VK.VK_IMAGE_LAYOUT_UNDEFINED);
        var cmdBuf = Immediate!.Acquire();
        try
        {
            tex.GenerateMipmap(cmdBuf.CmdBuffer);
        }
        catch
        {
            Discard(cmdBuf);
            throw;
        }
        Immediate!.Submit(cmdBuf);
        levels = tex.NumLevels;
    }

    public void MarkDirty(in BufferHandle handle)
    {
        var buf = BuffersPool.Get(handle);
        if (buf is null || !buf.Valid)
        {
            _logger.LogError("Buffer handle is invalid for marking dirty: {HANDLE}", handle);
            return;
        }
        buf.MarkDirty();
    }

    public void MarkHostWrite(in BufferHandle handle, size_t offset, size_t size)
    {
        var buf = BuffersPool.Get(handle);
        if (buf is null || !buf.Valid)
        {
            _logger.LogError("Buffer handle is invalid for marking host write: {HANDLE}", handle);
            return;
        }
        buf.CommitHostWrite(offset, size);
    }

    public void Wait(in SubmitHandle handle, bool reset = true)
    {
        using var t = _tracer.BeginScope(nameof(Wait), nameof(IContext));
        if (!handle.Empty)
        {
            Immediate!.Wait(handle, reset);
            return;
        }
        try
        {
            WaitDeviceIdle();
        }
        catch (VkException ex) when (ex.Result == VkResult.ErrorDeviceLost)
        {
            // Nothing runs on a lost device anymore
            _logger.LogWarning("The device was lost while waiting for it to become idle.");
        }
    }

    public void WaitAll(bool reset = true)
    {
        using var t = _tracer.BeginScope(nameof(WaitAll), nameof(IContext));
        Immediate!.WaitAll(reset);
    }

    public bool IsReady(in SubmitHandle handle)
    {
        using var t = _tracer.BeginScope(nameof(IsReady), nameof(IContext));
        return Immediate!.IsReady(handle);
    }

    public void Destroy(in ComputePipelineHandle handle)
    {
        ComputePipelinesPool.Destroy(handle);
    }

    public void Destroy(in RenderPipelineHandle handle)
    {
        RenderPipelinesPool.Destroy(handle);
    }

    public void Destroy(in ShaderModuleHandle handle)
    {
        ShaderModulesPool.Destroy(handle);
    }

    public void Destroy(in SamplerHandle handle)
    {
        SamplersPool.Destroy(handle);
    }

    public void Destroy(in BufferHandle handle)
    {
        BuffersPool.Destroy(handle);
    }

    public void Destroy(in TextureHandle handle)
    {
        TexturesPool.Destroy(handle);
        AwaitingCreation = true; // make the validation layers happy
    }

    public void Destroy(in QueryPoolHandle handle)
    {
        QueriesPool.Destroy(handle);
    }
    #endregion
}
