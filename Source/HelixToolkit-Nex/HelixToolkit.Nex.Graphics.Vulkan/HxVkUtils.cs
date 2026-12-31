namespace HelixToolkit.Nex.Graphics.Vulkan;

internal class HxVkUtils
{
    private static readonly ILogger _logger = LogManager.Create<HxVkUtils>();

    public static unsafe uint32_t FindQueueFamilyIndex(
        VulkanContext ctx,
        VkQueueFlags flags
    )
    {
        uint32_t queueFamilyCount = 0;
        // Use a temporary variable to avoid taking the address of a local variable directly
        uint32_t tempQueueFamilyCount = 0;
        ctx.InstanceApi.vkGetPhysicalDeviceQueueFamilyProperties2(ctx.VkPhysicalDevice, &tempQueueFamilyCount, null);
        queueFamilyCount = tempQueueFamilyCount;

        var queueFamilies = Enumerable
            .Repeat(new VkQueueFamilyProperties2(), (int)queueFamilyCount)
            .ToArray();
        using var pQueueFamilies = queueFamilies.Pin();
        {
            ctx.InstanceApi.vkGetPhysicalDeviceQueueFamilyProperties2(
                ctx.VkPhysicalDevice,
                &tempQueueFamilyCount,
                (VkQueueFamilyProperties2*)pQueueFamilies.Pointer
            );
        }

        uint32_t findDedicatedQueueFamilyIndex(VkQueueFlags require, VkQueueFlags avoid)
        {
            for (uint32_t i = 0; i < queueFamilyCount; i++)
            {
                if (
                    (queueFamilies[i].queueFamilyProperties.queueFlags & require) == require
                    && (queueFamilies[i].queueFamilyProperties.queueFlags & avoid) == 0
                    && queueFamilies[i].queueFamilyProperties.queueCount > 0
                )
                {
                    return i;
                }
            }
            return DeviceQueues.INVALID;
        }

        // dedicated queue for compute
        if (flags.HasAllFlags(VK.VK_QUEUE_COMPUTE_BIT))
        {
            var q = findDedicatedQueueFamilyIndex(flags, VK.VK_QUEUE_GRAPHICS_BIT);
            if (q != DeviceQueues.INVALID)
                return q;
        }

        // dedicated queue for transfer
        if (flags.HasAllFlags(VK.VK_QUEUE_TRANSFER_BIT))
        {
            var q = findDedicatedQueueFamilyIndex(flags, VK.VK_QUEUE_GRAPHICS_BIT);
            if (q != DeviceQueues.INVALID)
                return q;
        }

        // any suitable
        return findDedicatedQueueFamilyIndex(flags, 0);
    }

    public static VmaAllocator CreateVmaAllocator(
        in VkPhysicalDevice physDev,
        in VkDevice device,
        in VkInstance instance,
        in VkVersion apiVersion
    )
    {
        unsafe
        {
            VmaAllocatorCreateInfo ci = new()
            {
                flags = VmaAllocatorCreateFlags.BufferDeviceAddress,
                physicalDevice = physDev,
                device = device,
                instance = instance,
                vulkanApiVersion = apiVersion,
            };

            Vma.vmaCreateAllocator(ci, out var vmaAllocator).CheckResult();
            return vmaAllocator;
        }
    }

    public static unsafe VkSpecializationInfo GetPipelineShaderStageSpecializationInfo(
        in SpecializationConstantDesc desc,
        VkSpecializationMapEntry* outEntries,
        void* dataStorage
    )
    {
        uint32_t numEntries = desc.NumSpecializationConstants();
        if (outEntries != null)
        {
            for (uint32_t i = 0; i < numEntries; i++)
            {
                outEntries[i] = new()
                {
                    constantID = desc.Entries[i].ConstantId,
                    offset = desc.Entries[i].Offset,
                    size = desc.Entries[i].Size,
                };
            }
        }

        return new VkSpecializationInfo
        {
            mapEntryCount = numEntries,
            pMapEntries = outEntries,
            dataSize = (nuint)desc.Data.Length,
            pData = dataStorage,
        };
    }

    public static unsafe VkBindImageMemoryInfo GetBindImageMemoryInfo(
        VkBindImagePlaneMemoryInfo* next,
        in VkImage image,
        in VkDeviceMemory memory
    )
    {
        return new VkBindImageMemoryInfo
        {
            pNext = next,
            image = image,
            memory = memory,
            memoryOffset = 0,
        };
    }

    public static unsafe VkPipelineShaderStageCreateInfo GetPipelineShaderStageCreateInfo(
        VkShaderStageFlags stage,
        in VkShaderModule shaderModule,
        in VkUtf8ReadOnlyString entryPoint,
        VkSpecializationInfo* specializationInfo
    )
    {
        return new VkPipelineShaderStageCreateInfo
        {
            stage = stage,
            module = shaderModule,
            pName = entryPoint,
            pSpecializationInfo = specializationInfo,
        };
    }

    public static uint32_t FindMemoryType(
        VulkanContext ctx,
        uint32_t memoryTypeBits,
        VkMemoryPropertyFlags flags
    )
    {
        VkPhysicalDeviceMemoryProperties2 memProperties = new();
        unsafe
        {
            ctx.InstanceApi.vkGetPhysicalDeviceMemoryProperties2(ctx.VkPhysicalDevice, &memProperties);
        }

        for (uint32_t i = 0; i < memProperties.memoryProperties.memoryTypeCount; i++)
        {
            bool hasProperties =
                (memProperties.memoryProperties.memoryTypes[(int)i].propertyFlags & flags) == flags;
            if (((memoryTypeBits & (1u << (int)i)) != 0) && hasProperties) // Cast 'i' to int for the shift operation
            {
                return i;
            }
        }

        HxDebug.Assert(false, "Failed to find suitable memory type for the requested properties.");

        return 0;
    }

    public static ResultCode GetAllocationError(VkResult reason) =>
        reason is VkResult.ErrorOutOfDeviceMemory or VkResult.ErrorOutOfHostMemory
            ? ResultCode.OutOfMemory
            : ResultCode.RuntimeError;

    public static VkResult AllocateMemory2(
        VulkanContext ctx,
        in VkMemoryRequirements2 memRequirements,
        VkMemoryPropertyFlags props,
        out VkDeviceMemory outMemory
    )
    {
        outMemory = new VkDeviceMemory();
        unsafe
        {
            VkMemoryAllocateFlagsInfo memoryAllocateFlagsInfo = new()
            {
                flags = VkMemoryAllocateFlags.DeviceAddress,
            };
            VkMemoryAllocateInfo ai = new()
            {
                pNext = &memoryAllocateFlagsInfo,
                allocationSize = memRequirements.memoryRequirements.size,
                memoryTypeIndex = FindMemoryType(
                    ctx,
                    memRequirements.memoryRequirements.memoryTypeBits,
                    props
                ),
            };
            fixed (VkDeviceMemory* pOutMemory = &outMemory)
            {
                return ctx.DeviceApi.vkAllocateMemory(&ai, null, pOutMemory);
            }
        }
    }

    public static unsafe VkDescriptorSetLayoutBinding GetDSLBinding(
        uint32_t binding,
        VkDescriptorType descriptorType,
        uint32_t descriptorCount,
        VkShaderStageFlags stageFlags,
        VkSampler* immutableSamplers = null
    )
    {
        return new VkDescriptorSetLayoutBinding
        {
            binding = binding,
            descriptorType = descriptorType,
            descriptorCount = descriptorCount,
            stageFlags = stageFlags,
            pImmutableSamplers = immutableSamplers,
        };
    }

    public static VkSampleCountFlags GetVulkanSampleCountFlags(
        uint32_t numSamples,
        VkSampleCountFlags maxSamplesMask
    )
    {
        if (numSamples <= 1 || VK.VK_SAMPLE_COUNT_2_BIT > maxSamplesMask)
        {
            return VK.VK_SAMPLE_COUNT_1_BIT;
        }
        if (numSamples <= 2 || VK.VK_SAMPLE_COUNT_4_BIT > maxSamplesMask)
        {
            return VK.VK_SAMPLE_COUNT_2_BIT;
        }
        if (numSamples <= 4 || VK.VK_SAMPLE_COUNT_8_BIT > maxSamplesMask)
        {
            return VK.VK_SAMPLE_COUNT_4_BIT;
        }
        if (numSamples <= 8 || VK.VK_SAMPLE_COUNT_16_BIT > maxSamplesMask)
        {
            return VK.VK_SAMPLE_COUNT_8_BIT;
        }
        if (numSamples <= 16 || VK.VK_SAMPLE_COUNT_32_BIT > maxSamplesMask)
        {
            return VK.VK_SAMPLE_COUNT_16_BIT;
        }
        if (numSamples <= 32 || VK.VK_SAMPLE_COUNT_64_BIT > maxSamplesMask)
        {
            return VK.VK_SAMPLE_COUNT_32_BIT;
        }
        return VK.VK_SAMPLE_COUNT_64_BIT;
    }

    public static VkExtent2D GetImagePlaneExtent(
        in VkExtent2D plane0,
        Format format,
        uint32_t plane
    )
    {
        switch (format)
        {
            case Format.YUV_NV12:
                return new VkExtent2D()
                {
                    width = plane0.width >> (int)plane,
                    height = plane0.height >> (int)plane,
                };
            case Format.YUV_420p:
                return new VkExtent2D()
                {
                    width = plane0.width >> (plane != 0 ? 1 : 0),
                    height = plane0.height >> (plane != 0 ? 1 : 0),
                };
        }
        return plane0;
    }

    public static bool HasExtension(in ReadOnlySpan<byte> ext, IList<VkExtensionProperties> props)
    {
        unsafe
        {
            foreach (var p in props)
            {
                int len = 0;
                while (p.extensionName[len] != 0)
                {
                    len++;
                }
                var span = new ReadOnlySpan<byte>(p.extensionName, len);
                if (ext.SequenceCompareTo(span) == 0)
                    return true;
            }
            return false;
        }
    }

    /// <summary>Copies a UTF-8 name into a managed string.</summary>
    public static string ToName(ReadOnlySpan<byte> name) => System.Text.Encoding.UTF8.GetString(name);

    public static void GetOptimalValidationLayers(
        HashSet<string> availableLayers,
        List<string> instanceLayers
    )
    {
        List<string> nvidia = [
            "VK_LAYER_NV_optimus",
        ];
        if (ValidateLayers(availableLayers, nvidia))
        {
            instanceLayers.AddRange(nvidia);
        }

        // The preferred validation layer is "VK_LAYER_KHRONOS_validation"
        List<string> validationLayers =
        [
            "VK_LAYER_KHRONOS_validation",
            "VK_LAYER_KHRONOS_synchronization2",
        ];

        if (ValidateLayers(availableLayers, validationLayers))
        {
            instanceLayers.AddRange(validationLayers);
            return;
        }

        // Otherwise we fallback to using the LunarG meta layer
        validationLayers = ["VK_LAYER_LUNARG_standard_validation"];

        if (ValidateLayers(availableLayers, validationLayers))
        {
            instanceLayers.AddRange(validationLayers);
            return;
        }

        // Otherwise we attempt to enable the individual layers that compose the LunarG meta layer since it doesn't exist
        validationLayers =
        [
            "VK_LAYER_GOOGLE_threading",
            "VK_LAYER_LUNARG_parameter_validation",
            "VK_LAYER_LUNARG_object_tracker",
            "VK_LAYER_LUNARG_core_validation",
            "VK_LAYER_GOOGLE_unique_objects",
        ];

        if (ValidateLayers(availableLayers, validationLayers))
        {
            instanceLayers.AddRange(validationLayers);
            return;
        }

        // Otherwise as a last resort we fallback to attempting to enable the LunarG core layer
        validationLayers = ["VK_LAYER_LUNARG_core_validation"];

        if (ValidateLayers(availableLayers, validationLayers))
        {
            instanceLayers.AddRange(validationLayers);
            return;
        }
    }

    private static bool ValidateLayers(HashSet<string> availableLayers, List<string> required)
    {
        return required.TrueForAll(availableLayers.Contains);
    }

    public ref struct SwapChainSupportDetails
    {
        public VkSurfaceCapabilitiesKHR Capabilities;
        public ReadOnlySpan<VkSurfaceFormatKHR> Formats;
        public ReadOnlySpan<VkPresentModeKHR> PresentModes;
    }

    public static SwapChainSupportDetails QuerySwapChainSupport(
        VkInstanceApi instanceApi,
        in VkPhysicalDevice physicalDevice,
        in VkSurfaceKHR surface
    )
    {
        SwapChainSupportDetails details = new();
        instanceApi.vkGetPhysicalDeviceSurfaceCapabilitiesKHR(
                physicalDevice,
                surface,
                out details.Capabilities
            )
            .CheckResult();

        instanceApi
            .vkGetPhysicalDeviceSurfaceFormatsKHR(physicalDevice, surface, out uint formatCount)
            .CheckResult();
        var formats = new VkSurfaceFormatKHR[formatCount];
        instanceApi
            .vkGetPhysicalDeviceSurfaceFormatsKHR(physicalDevice, surface, formats)
            .CheckResult();
        details.Formats = formats;

        instanceApi
            .vkGetPhysicalDeviceSurfacePresentModesKHR(physicalDevice, surface, out uint modeCount)
            .CheckResult();
        var presentModes = new VkPresentModeKHR[modeCount];
        instanceApi
            .vkGetPhysicalDeviceSurfacePresentModesKHR(physicalDevice, surface, presentModes)
            .CheckResult();
        details.PresentModes = presentModes;
        return details;
    }

    public static uint32_t CalcNumMipLevels(uint32_t width, uint32_t height, uint32_t depth = 1)
    {
        int32_t levels = 1;

        while ((width | height | depth) >> levels != 0)
            levels++;

        return (uint32_t)levels;
    }

    public static bool ValidateImageLimits(
        VkImageType imageType,
        VkSampleCountFlags samples,
        in VkExtent3D extent,
        in VkPhysicalDeviceLimits limits,
        out ResultCode result
    )
    {
        if (samples != VK.VK_SAMPLE_COUNT_1_BIT && !(imageType == VK.VK_IMAGE_TYPE_2D))
        {
            _logger.LogError("Multisampling is supported only for 2D images");
            result = ResultCode.ArgumentOutOfRange;
            return false;
        }
        if (
            imageType == VK.VK_IMAGE_TYPE_2D
            && !(
                extent.width <= limits.maxImageDimension2D
                && extent.height <= limits.maxImageDimension2D
            )
        )
        {
            _logger.LogError("2D texture size exceeded");
            result = ResultCode.ArgumentOutOfRange;
            return false;
        }
        if (
            imageType == VK.VK_IMAGE_TYPE_3D
            && !(
                extent.width <= limits.maxImageDimension3D
                && extent.height <= limits.maxImageDimension3D
                && extent.depth <= limits.maxImageDimension3D
            )
        )
        {
            _logger.LogError("3D texture size exceeded");
            result = ResultCode.ArgumentOutOfRange;
            return false;
        }
        result = ResultCode.Ok;
        return true;
    }

    public static ResultCode ValidateRange(
        in VkExtent3D ext,
        uint32_t numLevels,
        in TextureRangeDesc range
    )
    {
        if (
            !(
                range.Dimensions.Width > 0 && range.Dimensions.Height > 0
                || range.Dimensions.Depth > 0
                || range.NumLayers > 0
                || range.NumMipLevels > 0
            )
        )
        {
            _logger.LogError("width, height, depth numLayers, and numMipLevels must be > 0");
            return ResultCode.ArgumentOutOfRange;
        }
        if (range.MipLevel > numLevels)
        {
            _logger.LogError(
                "range.MipLevel exceeds texture mip-levels: {MipLevel} > {NumLevels}",
                range.MipLevel,
                numLevels
            );
            return ResultCode.ArgumentOutOfRange;
        }

        uint32_t texWidth = Math.Max(ext.width >> (int)range.MipLevel, 1u);
        uint32_t texHeight = Math.Max(ext.height >> (int)range.MipLevel, 1u);
        uint32_t texDepth = Math.Max(ext.depth >> (int)range.MipLevel, 1u);

        if (
            range.Dimensions.Width > texWidth
            || range.Dimensions.Height > texHeight
            || range.Dimensions.Depth > texDepth
        )
        {
            _logger.LogError(
                "range dimensions exceed texture dimensions: {RangeWidth}x{RangeHeight}x{RangeDepth} > {TexWidth}x{TexHeight}x{TexDepth}",
                range.Dimensions.Width,
                range.Dimensions.Height,
                range.Dimensions.Depth,
                texWidth,
                texHeight,
                texDepth
            );
            return ResultCode.ArgumentOutOfRange;
        }
        if (
            range.Offset.X > texWidth - range.Dimensions.Width
            || range.Offset.Y > texHeight - range.Dimensions.Height
            || range.Offset.Z > texDepth - range.Dimensions.Depth
        )
        {
            _logger.LogError(
                "range offset exceeds texture dimensions: {OffsetX}x{OffsetY}x{OffsetZ} > {TexWidth}x{TexHeight}x{TexDepth}",
                range.Offset.X,
                range.Offset.Y,
                range.Offset.Z,
                texWidth,
                texHeight,
                texDepth
            );
            return ResultCode.ArgumentOutOfRange;
        }

        return ResultCode.Ok;
    }

    /// <summary>
    /// Gets the size in bytes of one layer of a mip level. The result is 64-bit because a layer of
    /// a large texture can exceed 4 GiB.
    /// </summary>
    public static uint64_t GetTextureBytesPerLayer(
        uint32_t width,
        uint32_t height,
        Format format,
        uint32_t level
    )
    {
        uint32_t levelWidth = Math.Max(width >> (int)level, 1u);
        uint32_t levelHeight = Math.Max(height >> (int)level, 1u);

        ref TextureFormatProperties props = ref TextureFormatProperties.GetProperty(format);

        if (!props.Compressed)
        {
            return (uint64_t)props.BytesPerBlock * levelWidth * levelHeight;
        }

        uint32_t blockWidth = Math.Max(props.BlockWidth, 1u);
        uint32_t blockHeight = Math.Max(props.BlockHeight, 1u);
        uint32_t widthInBlocks = (levelWidth + blockWidth - 1) / blockWidth;
        uint32_t heightInBlocks = (levelHeight + blockHeight - 1) / blockHeight;
        return (uint64_t)widthInBlocks * heightInBlocks * props.BytesPerBlock;
    }

    /// <summary>
    /// Gets the size in bytes of one plane of the first mip level of a layer.
    /// </summary>
    public static uint64_t GetTextureBytesPerPlane(
        uint32_t width,
        uint32_t height,
        Format format,
        uint32_t plane
    )
    {
        ref var props = ref TextureFormatProperties.GetProperty(format);

        HxDebug.Assert(plane < props.NumPlanes);

        return format switch
        {
            Format.YUV_NV12 => (uint64_t)width * height / (plane + 1),
            Format.YUV_420p => (uint64_t)width * height / (plane != 0 ? 4u : 1u),
            _ => GetTextureBytesPerLayer(width, height, format, 0),
        };
    }
}
