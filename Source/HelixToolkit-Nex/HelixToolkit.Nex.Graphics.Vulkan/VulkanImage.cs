namespace HelixToolkit.Nex.Graphics.Vulkan;

internal sealed class VulkanImage : IDisposable
{
    private static readonly ILogger _logger = LogManager.Create<VulkanImage>();
    private readonly VulkanContext? _ctx;
    private VkImage _vkImage = VkImage.Null;

    private readonly VkDeviceMemory[] _memory =
    [
        VkDeviceMemory.Null,
        VkDeviceMemory.Null,
        VkDeviceMemory.Null,
    ];
    private VmaAllocation _vmaAllocation = VmaAllocation.Null;
    private VkFormatProperties _formatProperties = new();
    private readonly string? _debugName;

    // current image layout
    public VkImageLayout ImageLayout = VkImageLayout.Undefined;

    public bool IsSwapchainImage { get; } = false;
    public bool IsOwningVkImage { internal set; get; } = true;
    public bool IsResolveAttachment { set; get; } = false; // autoset by cmdBeginRendering() for extra synchronization

    public uint32_t NumLevels { private set; get; } = 1u;
    public uint32_t NumLayers { private set; get; } = 1u;
    public VkSampleCountFlags SampleCount { private set; get; } = VkSampleCountFlags.None;
    public bool IsDepthFormat { get; } = false;
    public bool IsStencilFormat { get; } = false;
    public readonly VkExtent3D Extent;
    public readonly VkImageType ImageType;
    public readonly VkFormat ImageFormat = VkFormat.Undefined;
    public readonly VkImageView[][] ImageViewForFramebuffer = new VkImageView[
        Constants.MAX_MIP_LEVELS
    ][]; // max 6 faces for cubemap rendering
    public readonly VkImageView[] ImageViewForFramebufferMultiview = new VkImageView[
        Constants.MAX_MIP_LEVELS
    ];
    public readonly VkImageUsageFlags UsageFlags = 0;
    public VkImage Image => _vkImage;

    // precached image views - owned by this VulkanImage
    public VkImageView ImageView { set; get; } = VkImageView.Null; // default view with all mip-levels
    public VkImageView ImageViewStorage { internal set; get; } = VkImageView.Null; // default view with identity swizzle (all mip-levels)
    public nint MappedPtr { get; private set; } = IntPtr.Zero;
    public bool Valid => _ctx is not null && Image != VkImage.Null && UsageFlags != 0;

    public bool IsSampledImage => UsageFlags.HasAllFlags(VK.VK_IMAGE_USAGE_SAMPLED_BIT);
    public bool IsStorageImage => UsageFlags.HasAllFlags(VK.VK_IMAGE_USAGE_STORAGE_BIT);
    public bool IsColorAttachment => UsageFlags.HasAllFlags(VK.VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT);
    public bool IsDepthAttachment =>
        UsageFlags.HasAllFlags(VK.VK_IMAGE_USAGE_DEPTH_STENCIL_ATTACHMENT_BIT);
    public bool IsAttachment =>
        UsageFlags.HasAllFlags(VK.VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT)
        | UsageFlags.HasAllFlags(VK.VK_IMAGE_USAGE_DEPTH_STENCIL_ATTACHMENT_BIT);

    public bool IsInputAttachment => UsageFlags.HasAllFlags(VK.VK_IMAGE_USAGE_INPUT_ATTACHMENT_BIT);

    public VulkanImage() { }

    public VulkanImage(
        VulkanContext ctx,
        VkImage image,
        VkImageUsageFlags usage,
        VkExtent3D extent,
        VkImageType type,
        VkFormat format,
        bool isDepthFormat,
        bool isStencilFormat,
        bool isSwapchainImage,
        bool isOwningVkImage,
        string? debugName = null
    )
        : this(
            ctx,
            usage,
            extent,
            type,
            format,
            VkSampleCountFlags.None,
            0,
            0,
            isDepthFormat,
            isStencilFormat,
            debugName
        )
    {
        this._ctx = ctx;
        _vkImage = image;
        IsSwapchainImage = isSwapchainImage;
        IsOwningVkImage = isOwningVkImage; // this image is not owned by this class, so don't destroy it
    }

    public VulkanImage(
        VulkanContext ctx,
        VkImageUsageFlags usage,
        VkExtent3D extent,
        VkImageType type,
        VkFormat format,
        VkSampleCountFlags samples,
        uint32_t numLevels,
        uint32_t numLayers,
        bool isDepthFormat,
        bool isStencilFormat,
        string? debugName
    )
    {
        this._ctx = ctx;
        UsageFlags = usage;
        Extent = extent;
        ImageType = type;
        ImageFormat = format;
        SampleCount = samples;
        NumLevels = numLevels > 0 ? numLevels : 1u; // at least one level
        NumLayers = numLayers > 0 ? numLayers : 1u; // at least one layer
        IsDepthFormat = isDepthFormat || format.IsDepthFormat();
        IsStencilFormat = isStencilFormat || format.IsStencilFormat();
        this._debugName = debugName;

        for (int i = 0; i < Constants.MAX_MIP_LEVELS; i++)
        {
            ImageViewForFramebuffer[i] = new VkImageView[6];
            for (int j = 0; j < 6; j++)
            {
                ImageViewForFramebuffer[i][j] = VkImageView.Null;
            }
        }
    }

    public ResultCode Create(
        VkImageCreateFlags vkCreateFlags,
        VkMemoryPropertyFlags memFlags,
        in VkComponentMapping mapping,
        VkImageViewType vkImageViewType,
        VkSamplerYcbcrConversionInfo? samplerYcbcrInfo,
        bool isDisjoint,
        bool isMultiPlanar
    )
    {
        if (!IsOwningVkImage)
        {
            _logger.LogError(
                "Cannot create a VulkanImage that doesn't own its VkImage. DebugName: {DEBUG_NAME}",
                _debugName
            );
            return ResultCode.InvalidState;
        }
        uint32_t numPlanes = ImageFormat.GetNumImagePlanes();
        string debugNameImage = $"Image: {_debugName ?? string.Empty}";
        string debugNameImageView = $"ImageView: {_debugName ?? string.Empty}";

        VkImageCreateInfo ci = new()
        {
            pNext = null,
            flags = vkCreateFlags,
            imageType = ImageType,
            format = ImageFormat,
            extent = Extent,
            mipLevels = NumLevels,
            arrayLayers = NumLayers,
            samples = SampleCount,
            tiling = VK.VK_IMAGE_TILING_OPTIMAL,
            usage = UsageFlags,
            sharingMode = VK.VK_SHARING_MODE_EXCLUSIVE,
            queueFamilyIndexCount = 0,
            pQueueFamilyIndices = null,
            initialLayout = VK.VK_IMAGE_LAYOUT_UNDEFINED,
        };

        if (_ctx!.UseVmaAllocator && numPlanes == 1)
        {
            unsafe
            {
                VmaAllocationCreateInfo vmaAllocInfo = new()
                {
                    usage = VmaMemoryUsage.AutoPreferDevice,
                    flags = memFlags.HasAllFlags(VK.VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT)
                        ? VmaAllocationCreateFlags.HostAccessRandom
                        : VmaAllocationCreateFlags.None,
                };

                var ret = Vma.vmaCreateImage(
                    _ctx!.VmaAllocator,
                    &ci,
                    &vmaAllocInfo,
                    out _vkImage,
                    out _vmaAllocation,
                    out _
                );
                if (ret != VK.VK_SUCCESS)
                {
                    _logger.LogError(
                        "Failed: error result: {RESULT}, memflags: {FLAG},  imageformat: {FORMAT}",
                        ret,
                        memFlags,
                        ImageFormat
                    );
                    _logger.LogError("VmaCreateImage() failed");
                    return HxVkUtils.GetAllocationError(ret);
                }
                // handle memory-mapped buffers
                if (memFlags.HasAllFlags(VK.VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT))
                {
                    void* mappedPtr;
                    Vma.vmaMapMemory(_ctx!.VmaAllocator, _vmaAllocation, &mappedPtr).CheckResult();
                    MappedPtr = (nint)mappedPtr;
                }
            }
        }
        else
        {
            unsafe
            {
                fixed (VkImage* pImage = &_vkImage)
                {
                    _ctx!.DeviceApi.vkCreateImage(&ci, null, pImage).CheckResult();
                }

                // back the image with some memory
                int kNumMaxImagePlanes = _memory.Length;

                VkMemoryRequirements2[] memRequirements =
                [
                    new VkMemoryRequirements2(),
                    new VkMemoryRequirements2(),
                    new VkMemoryRequirements2(),
                ];
                VkImagePlaneMemoryRequirementsInfo[] planes =
                [
                    new() { planeAspect = VkImageAspectFlags.Plane0 },
                    new() { planeAspect = VkImageAspectFlags.Plane1 },
                    new() { planeAspect = VkImageAspectFlags.Plane2 },
                ];
                var imgRequirements = new VkImageMemoryRequirementsInfo2[kNumMaxImagePlanes];
                var bindImagePlaneMemoryInfo = new VkBindImagePlaneMemoryInfo[kNumMaxImagePlanes];
                var bindInfo = new VkBindImageMemoryInfo[kNumMaxImagePlanes];

                using var pMemInfo = bindImagePlaneMemoryInfo.Pin();
                using var pPlanes = planes.Pin();
                using var pImageReq = imgRequirements.Pin();
                using var pMemReq = memRequirements.Pin();

                for (int i = 0; i < kNumMaxImagePlanes; i++)
                {
                    imgRequirements[i] = new VkImageMemoryRequirementsInfo2
                    {
                        pNext = isDisjoint
                            ? &((VkImagePlaneMemoryRequirementsInfo*)pPlanes.Pointer)[i]
                            : null,
                        image = _vkImage,
                    };
                }

                uint numMemoryAllocations = isDisjoint ? numPlanes : 1;
                for (uint32_t p = 0; p != numMemoryAllocations; p++)
                {
                    _ctx!.DeviceApi.vkGetImageMemoryRequirements2(
                        &((VkImageMemoryRequirementsInfo2*)pImageReq.Pointer)[p],
                        &((VkMemoryRequirements2*)pMemReq.Pointer)[p]
                    );
                    var ret = HxVkUtils.AllocateMemory2(
                        _ctx!,
                        memRequirements[p],
                        memFlags,
                        out _memory[p]
                    );
                    if (ret != VkResult.Success)
                    {
                        _logger.LogError("Failed to allocate memory for image: {REASON}", ret);
                        return HxVkUtils.GetAllocationError(ret);
                    }
                }
                for (int i = 0; i < kNumMaxImagePlanes; i++)
                {
                    bindImagePlaneMemoryInfo[i] = new VkBindImagePlaneMemoryInfo
                    {
                        planeAspect = planes[i].planeAspect,
                    };
                    bindInfo[i] = new VkBindImageMemoryInfo
                    {
                        pNext = isDisjoint
                            ? &((VkBindImagePlaneMemoryInfo*)pMemInfo.Pointer)[i]
                            : null,
                        image = _vkImage,
                        memory = _memory[i],
                        memoryOffset = 0,
                    };
                }
                using var pBindInfo = bindInfo.Pin();

                _ctx!.DeviceApi.vkBindImageMemory2(
                        numMemoryAllocations,
                        (VkBindImageMemoryInfo*)pBindInfo.Pointer
                    )
                    .CheckResult();

                // handle memory-mapped images
                if (memFlags.HasAllFlags(VK.VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT) && numPlanes == 1)
                {
                    void* mappedPtr;
                    _ctx!.DeviceApi.vkMapMemory(_memory[0], 0, VK.VK_WHOLE_SIZE, 0, &mappedPtr)
                        .CheckResult();
                    MappedPtr = (nint)mappedPtr;
                }
            }
        }
        if (GraphicsSettings.EnableDebug && !string.IsNullOrEmpty(debugNameImage))
        {
            // set debug name for the image
            _ctx!.SetDebugObjectName(
                VK.VK_OBJECT_TYPE_IMAGE,
                (nuint)_vkImage,
                $"[Vk.Image]: {debugNameImage}"
            );
        }

        unsafe
        {
            fixed (VkFormatProperties* props = &_formatProperties)
            {
                // Get physical device's properties for the image's format
                _ctx!.InstanceApi.vkGetPhysicalDeviceFormatProperties(_ctx!.VkPhysicalDevice, ImageFormat, props);
            }
        }

        VkImageAspectFlags aspect = 0;
        if (IsDepthFormat || IsStencilFormat)
        {
            if (IsDepthFormat)
            {
                aspect |= VK.VK_IMAGE_ASPECT_DEPTH_BIT;
            }
            else if (IsStencilFormat)
            {
                aspect |= VK.VK_IMAGE_ASPECT_STENCIL_BIT;
            }
        }
        else
        {
            aspect = VK.VK_IMAGE_ASPECT_COLOR_BIT;
        }

        ImageView = CreateImageView(
            vkImageViewType,
            ImageFormat,
            aspect,
            0,
            VK.VK_REMAINING_MIP_LEVELS,
            0,
            NumLayers,
            mapping,
            samplerYcbcrInfo,
            debugNameImageView
        );

        if (UsageFlags.HasAllFlags(VK.VK_IMAGE_USAGE_STORAGE_BIT))
        {
            if (!mapping.Identity())
            {
                // use identity swizzle for storage images
                ImageViewStorage = CreateImageView(
                    vkImageViewType,
                    ImageFormat,
                    aspect,
                    0,
                    VK.VK_REMAINING_MIP_LEVELS,
                    0,
                    NumLayers,
                    new VkComponentMapping(),
                    samplerYcbcrInfo,
                    debugNameImageView
                );
                HxDebug.Assert(ImageViewStorage != VkImageView.Null);
            }
        }

        if (ImageView == VkImageView.Null)
        {
            _logger.LogError("Cannot create VkImageView");
            return ResultCode.RuntimeError;
        }
        return ResultCode.Ok;
    }

    public VkImageView CreateImageView(
        VkImageViewType type,
        VkFormat format,
        VkImageAspectFlags aspectMask,
        uint32_t baseLevel,
        uint32_t numLevels = VK.VK_REMAINING_MIP_LEVELS,
        uint32_t baseLayer = 0,
        uint32_t numLayers = 1,
        string? debugName = null
    )
    {
        return CreateImageView(
            type,
            format,
            aspectMask,
            baseLevel,
            numLevels,
            baseLayer,
            numLayers,
            new VkComponentMapping(),
            null,
            debugName
        );
    }

    /*
     * Setting `numLevels` to a non-zero value will override `mipLevels_` value from the original Vulkan image, and can be used to create
     * image views with different number of levels.
     */
    public VkImageView CreateImageView(
        VkImageViewType type,
        VkFormat format,
        VkImageAspectFlags aspectMask,
        uint32_t baseLevel,
        uint32_t numLevels,
        uint32_t baseLayer,
        uint32_t numLayers,
        in VkComponentMapping components,
        in VkSamplerYcbcrConversionInfo? ycbcr = null,
        string? debugName = null
    )
    {
        unsafe
        {
            VkSamplerYcbcrConversionInfo cYcbcr = ycbcr is null
                ? new VkSamplerYcbcrConversionInfo()
                : ycbcr.Value;
            VkImageViewCreateInfo ci = new()
            {
                pNext = ycbcr is null ? null : &cYcbcr,
                image = _vkImage,
                viewType = type,
                format = format,
                components = components,
                subresourceRange = new()
                {
                    aspectMask = aspectMask,
                    baseMipLevel = baseLevel,
                    levelCount = numLevels > 0 ? numLevels : NumLevels,
                    baseArrayLayer = baseLayer,
                    layerCount = numLayers,
                },
            };
            VkImageView vkView = VkImageView.Null;
            _ctx!.DeviceApi.vkCreateImageView(&ci, null, &vkView).CheckResult();
            if (GraphicsSettings.EnableDebug && !string.IsNullOrEmpty(debugName))
            {
                _ctx!.SetDebugObjectName(
                    VK.VK_OBJECT_TYPE_IMAGE_VIEW,
                    (nuint)vkView.Handle,
                    $"[Vk.ImageView]: {debugName}"
                );
            }
            return vkView;
        }
    }

    public void GenerateMipmap(in VkCommandBuffer commandBuffer)
    {
        const VkFormatFeatureFlags formatFeatureMask = (
            VK.VK_FORMAT_FEATURE_BLIT_SRC_BIT | VK.VK_FORMAT_FEATURE_BLIT_DST_BIT
        );

        bool hardwareDownscalingSupported =
            (_formatProperties.optimalTilingFeatures & formatFeatureMask) == formatFeatureMask;

        if (!hardwareDownscalingSupported)
        {
            _logger.LogWarning(
                "Doesn't support hardware downscaling of this image format: {FORMAT}",
                ImageFormat
            );
            return;
        }
        // Choose linear filter for color formats if supported by the device, else use nearest filter
        // Choose nearest filter by default for depth/stencil formats
        var isDepthOrStencilFormat = IsDepthFormat || IsStencilFormat;
        var imageFilterLinear = _formatProperties.optimalTilingFeatures.HasAllFlags(
            VK.VK_FORMAT_FEATURE_SAMPLED_IMAGE_FILTER_LINEAR_BIT
        );
        var blitFilter = VK.VK_FILTER_NEAREST;
        if (isDepthOrStencilFormat)
        {
            blitFilter = VK.VK_FILTER_NEAREST;
        }
        if (imageFilterLinear)
        {
            blitFilter = VK.VK_FILTER_LINEAR;
        }
        VkImageAspectFlags imageAspectFlags = GetImageAspectFlags();

        unsafe
        {
            if (GraphicsSettings.EnableDebug)
            {
                VkUtf8ReadOnlyString label = "GenerateMipMaps"u8;
                VkDebugUtilsLabelEXT utilsLabel = new() { pLabelName = label };
                utilsLabel.color[0] = 1.0f;
                utilsLabel.color[1] = 0.75f;
                utilsLabel.color[2] = 1.0f;
                utilsLabel.color[3] = 1.0f;
                _ctx!.InstanceApi.vkCmdBeginDebugUtilsLabelEXT(commandBuffer, &utilsLabel);
            }

            VkImageLayout originalImageLayout = ImageLayout;

            HxDebug.Assert(originalImageLayout != VK.VK_IMAGE_LAYOUT_UNDEFINED);

            // 0: Transition the first level and all layers into VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL
            TransitionLayout(
                commandBuffer,
                VK.VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,
                new VkImageSubresourceRange
                {
                    aspectMask = imageAspectFlags,
                    baseMipLevel = 0,
                    levelCount = 1,
                    baseArrayLayer = 0,
                    layerCount = NumLayers,
                }
            );

            for (uint32_t layer = 0; layer < NumLayers; ++layer)
            {
                int32_t mipWidth = (int32_t)Extent.width;
                int32_t mipHeight = (int32_t)Extent.height;
                int32_t mipDepth = (int32_t)Extent.depth;

                for (uint32_t i = 1; i < NumLevels; ++i)
                {
                    // 1: Transition the i-th level to VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL; it will be copied into from the (i-1)-th layer
                    _ctx!.ImageMemoryBarrier2(
                        commandBuffer,
                        _vkImage,
                        new StageAccess2
                        {
                            Stage = VkPipelineStageFlags2.TopOfPipe,
                            Access = VkAccessFlags2.None,
                        },
                        new StageAccess2
                        {
                            Stage = VkPipelineStageFlags2.Transfer,
                            Access = VkAccessFlags2.TransferWrite,
                        },
                        VK.VK_IMAGE_LAYOUT_UNDEFINED, // oldImageLayout
                        VK.VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, // newImageLayout
                        new VkImageSubresourceRange(imageAspectFlags, i, 1, layer, 1)
                    );

                    int32_t nextLevelWidth = mipWidth > 1 ? mipWidth / 2 : 1;
                    int32_t nextLevelHeight = mipHeight > 1 ? mipHeight / 2 : 1;
                    int32_t nextLevelDepth = mipDepth > 1 ? mipDepth / 2 : 1;

                    // 2: Blit the image from the prev mip-level (i-1) (VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL) to the current mip-level (i)
                    // (VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL)

                    VkImageBlit blit = new()
                    {
                        srcSubresource = new VkImageSubresourceLayers(
                            imageAspectFlags,
                            i - 1,
                            layer,
                            1
                        ),
                        dstSubresource = new VkImageSubresourceLayers(
                            imageAspectFlags,
                            i,
                            layer,
                            1
                        ),
                    };
                    blit.srcOffsets[0] = new VkOffset3D(0, 0, 0);
                    blit.srcOffsets[1] = new VkOffset3D(mipWidth, mipHeight, mipDepth);
                    blit.dstOffsets[0] = new VkOffset3D(0, 0, 0);
                    blit.dstOffsets[1] = new VkOffset3D(
                        nextLevelWidth,
                        nextLevelHeight,
                        nextLevelDepth
                    );
                    _ctx!.DeviceApi.vkCmdBlitImage(
                        commandBuffer,
                        _vkImage,
                        VK.VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,
                        _vkImage,
                        VK.VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
                        1,
                        &blit,
                        blitFilter
                    );
                    // 3: Transition i-th level to VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL as it will be read from in the next iteration
                    _ctx!.ImageMemoryBarrier2(
                        commandBuffer,
                        _vkImage,
                        new StageAccess2
                        {
                            Stage = VkPipelineStageFlags2.Transfer,
                            Access = VkAccessFlags2.TransferWrite,
                        },
                        new StageAccess2
                        {
                            Stage = VkPipelineStageFlags2.Transfer,
                            Access = VkAccessFlags2.TransferRead,
                        },
                        VK.VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, /* oldImageLayout */
                        VK.VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, /* newImageLayout */
                        new VkImageSubresourceRange(imageAspectFlags, i, 1, layer, 1)
                    );

                    // Compute the size of the next mip-level
                    mipWidth = nextLevelWidth;
                    mipHeight = nextLevelHeight;
                    mipDepth = nextLevelDepth;
                }
            }

            // 4: Transition all levels and layers (faces) to their final layout
            _ctx!.ImageMemoryBarrier2(
                commandBuffer,
                _vkImage,
                new StageAccess2
                {
                    Stage = VkPipelineStageFlags2.Transfer,
                    Access = VkAccessFlags2.TransferRead,
                },
                new StageAccess2
                {
                    Stage = VkPipelineStageFlags2.AllCommands,
                    Access = VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite,
                },
                VK.VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, // oldImageLayout
                originalImageLayout, // newImageLayout
                new VkImageSubresourceRange(imageAspectFlags, 0, NumLevels, 0, NumLayers)
            );

            if (GraphicsSettings.EnableDebug)
            {
                _ctx!.InstanceApi.vkCmdEndDebugUtilsLabelEXT(commandBuffer);
            }

            ImageLayout = originalImageLayout;
        }
    }

    public void TransitionLayout(
        in VkCommandBuffer commandBuffer,
        VkImageLayout newImageLayout,
        VkImageSubresourceRange subresourceRange,
        StageAccess2 dstStageAccess = new()
    )
    {
        VkImageLayout oldImageLayout =
            ImageLayout == VK.VK_IMAGE_LAYOUT_ATTACHMENT_OPTIMAL
                ? (
                    IsDepthAttachment
                        ? VK.VK_IMAGE_LAYOUT_DEPTH_STENCIL_ATTACHMENT_OPTIMAL
                        : VK.VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL
                )
                : ImageLayout;

        if (newImageLayout == VK.VK_IMAGE_LAYOUT_ATTACHMENT_OPTIMAL)
        {
            newImageLayout = IsDepthAttachment
                ? VK.VK_IMAGE_LAYOUT_DEPTH_STENCIL_ATTACHMENT_OPTIMAL
                : VK.VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL;
        }

        var src = oldImageLayout.GetPipelineStageAccess();
        var dst = newImageLayout.GetPipelineStageAccess();

        dst.Stage |= dstStageAccess.Stage;
        dst.Access |= dstStageAccess.Access;

        if (IsDepthAttachment && IsResolveAttachment)
        {
            // https://registry.khronos.org/vulkan/specs/latest/html/vkspec.html#renderpass-resolve-operations
            src.Stage |= VkPipelineStageFlags2.ColorAttachmentOutput;
            dst.Stage |= VkPipelineStageFlags2.ColorAttachmentOutput;
            src.Access |= VkAccessFlags2.ColorAttachmentRead | VkAccessFlags2.ColorAttachmentWrite;
            dst.Access |= VkAccessFlags2.ColorAttachmentRead | VkAccessFlags2.ColorAttachmentWrite;
        }
        _ctx!.ImageMemoryBarrier2(
            commandBuffer,
            _vkImage,
            src,
            dst,
            oldImageLayout,
            newImageLayout,
            subresourceRange
        );
        ImageLayout = newImageLayout;
    }

    public VkImageAspectFlags GetImageAspectFlags()
    {
        VkImageAspectFlags flags = 0;

        flags |= IsDepthFormat ? VkImageAspectFlags.Depth : 0;
        flags |= IsStencilFormat ? VkImageAspectFlags.Stencil : 0;
        flags |= !(IsDepthFormat || IsStencilFormat) ? VkImageAspectFlags.Color : 0;

        return flags;
    }

    // framebuffers can render only into one level/layer
    public VkImageView GetOrCreateVkImageViewForFramebuffer(
        VulkanContext ctx,
        uint8_t level,
        uint16_t layer,
        uint viewMask
    )
    {
        HxDebug.Assert(level < Constants.MAX_MIP_LEVELS);
        HxDebug.Assert(layer < ImageViewForFramebuffer[0].Length);
        HxDebug.Assert(layer == 0 || viewMask == 0); // viewMask is only for multiview.

        if (level >= Constants.MAX_MIP_LEVELS || layer >= ImageViewForFramebuffer[0].Length)
        {
            return VkImageView.Null;
        }

        if (viewMask == 0 && ImageViewForFramebuffer[level][layer] != VkImageView.Null)
        {
            return ImageViewForFramebuffer[level][layer];
        }

        if (viewMask != 0 && ImageViewForFramebufferMultiview[level] != VkImageView.Null)
        {
            return ImageViewForFramebufferMultiview[level];
        }

        if (viewMask != 0)
        {
            // Multiview broadcasts each draw to the layers selected by the view mask, so the
            // attachment must be an array view over all of the image's layers.
            var multiview = CreateImageView(
                VK.VK_IMAGE_VIEW_TYPE_2D_ARRAY,
                ImageFormat,
                GetImageAspectFlags(),
                level,
                1u,
                0u,
                NumLayers,
                $"Image View: '{_debugName}' imageViewForFramebufferMultiview_[{level}]"
            );
            ImageViewForFramebufferMultiview[level] = multiview;
            return multiview;
        }

        var debugNameImageView =
            $"Image View: '{_debugName}' imageViewForFramebuffer_[{level}][{layer}]";

        var view = CreateImageView(
            VK.VK_IMAGE_VIEW_TYPE_2D,
            ImageFormat,
            GetImageAspectFlags(),
            level,
            1u,
            layer,
            1u,
            debugNameImageView
        );
        ImageViewForFramebuffer[level][layer] = view;
        return view;
    }

    public VulkanImage Clone()
    {
        if (!Valid)
        {
            _logger.LogError("Cannot clone an invalid VulkanImage.");
            return Null;
        }
        return new VulkanImage(
            _ctx!,
            _vkImage,
            UsageFlags,
            Extent,
            ImageType,
            ImageFormat,
            IsDepthFormat,
            IsStencilFormat,
            IsSwapchainImage,
            IsOwningVkImage,
            _debugName
        )
        {
            ImageLayout = ImageLayout,
            NumLevels = NumLevels,
            NumLayers = NumLayers,
            SampleCount = SampleCount,
            ImageView = ImageView,
            ImageViewStorage = ImageViewStorage,
            MappedPtr = MappedPtr,
        };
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

    private void Dispose(bool disposing)
    {
        if (!_disposedValue)
        {
            if (disposing)
            {
                if (!Valid)
                {
                    return;
                }
                var deviceApi = _ctx!.DeviceApi;
                if (ImageView.IsNotNull)
                {
                    var view = ImageView;
                    ImageView = VkImageView.Null;
                    _transferGuard.Release(
                        _ctx!,
                        () =>
                        {
                            unsafe
                            {
                                deviceApi.vkDestroyImageView(view, null);
                            }
                        }
                    );
                }

                for (size_t i = 0; i < Constants.MAX_MIP_LEVELS; i++)
                {
                    for (size_t j = 0; j < ImageViewForFramebuffer[0].Length; j++)
                    {
                        var v = ImageViewForFramebuffer[i][j];
                        if (v.IsNotNull)
                        {
                            _transferGuard.Release(
                                _ctx!,
                                () =>
                                {
                                    unsafe
                                    {
                                        deviceApi.vkDestroyImageView(v, null);
                                    }
                                }
                            );
                            ImageViewForFramebuffer[i][j] = VkImageView.Null;
                        }
                    }
                    for (size_t j = 0; j < 1; j++)
                    {
                        var v = ImageViewForFramebufferMultiview[i];
                        if (v.IsNotNull)
                        {
                            _transferGuard.Release(
                                _ctx!,
                                () =>
                                {
                                    unsafe
                                    {
                                        deviceApi.vkDestroyImageView(v, null);
                                    }
                                }
                            );
                            ImageViewForFramebufferMultiview[i] = VkImageView.Null;
                        }
                    }
                }

                if (!IsOwningVkImage)
                {
                    return; // this image is not owned by this class, so don't destroy it
                }

                if (ImageViewStorage.IsNotNull)
                {
                    var storage = ImageViewStorage;
                    ImageViewStorage = VkImageView.Null;
                    _transferGuard.Release(
                        _ctx!,
                        () =>
                        {
                            unsafe
                            {
                                deviceApi.vkDestroyImageView(storage, null);
                            }
                        }
                    );
                }

                if (_vmaAllocation.IsNotNull)
                {
                    if (MappedPtr.Valid())
                    {
                        Vma.vmaUnmapMemory(_ctx!.VmaAllocator, _vmaAllocation);
                    }
                    var image = _vkImage;
                    _transferGuard.Release(
                        _ctx!,
                        () =>
                        {
                            Vma.vmaDestroyImage(_ctx!.VmaAllocator, image, _vmaAllocation);
                        }
                    );
                }
                else
                {
                    if (MappedPtr.Valid())
                    {
                        deviceApi.vkUnmapMemory(_memory[0]);
                    }
                    var image = _vkImage;
                    var mem0 = _memory[0];
                    var mem1 = _memory[1];
                    var mem2 = _memory[2];
                    _transferGuard.Release(
                        _ctx!,
                        () =>
                        {
                            unsafe
                            {
                                deviceApi.vkDestroyImage(image, null);
                                if (mem0.IsNotNull)
                                {
                                    deviceApi.vkFreeMemory(mem0, null);
                                }
                                if (mem1.IsNotNull)
                                {
                                    deviceApi.vkFreeMemory(mem1, null);
                                }
                                if (mem2.IsNotNull)
                                {
                                    deviceApi.vkFreeMemory(mem2, null);
                                }
                            }
                        }
                    );
                }
            }

            // TODO: free unmanaged resources (unmanaged objects) and override finalizer
            // TODO: set large fields to null
            _disposedValue = true;
        }
    }

    // // TODO: override finalizer only if 'Dispose(bool disposing)' has code to free unmanaged resources
    // ~VulkanImage()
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

    public static readonly VulkanImage Null = new();
};
