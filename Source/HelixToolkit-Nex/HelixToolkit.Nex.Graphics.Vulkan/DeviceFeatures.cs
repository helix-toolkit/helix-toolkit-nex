namespace HelixToolkit.Nex.Graphics.Vulkan;

internal static class DeviceFeatures
{
    public static VkPhysicalDeviceFeatures CreateFeatures10(ref VkPhysicalDeviceFeatures supported)
    {
        if (supported.shaderSampledImageArrayDynamicIndexing != VkBool32.True)
        {
            throw new NotSupportedException(
                "Required Vulkan feature 'shaderSampledImageArrayDynamicIndexing' is not supported by this device."
            );
        }

        if (supported.shaderInt64 != VkBool32.True)
        {
            throw new NotSupportedException(
                "Required Vulkan feature 'shaderInt64' is not supported by this device."
            );
        }
        if (supported.shaderInt16 != VkBool32.True)
        {
            throw new NotSupportedException(
                "Required Vulkan feature 'shaderInt16' is not supported by this device."
            );
        }
        if (supported.shaderClipDistance != VkBool32.True)
        {
            throw new NotSupportedException(
                "Required Vulkan feature 'shaderClipDistance' is not supported by this device."
            );
        }
        return new VkPhysicalDeviceFeatures()
        {
            shaderClipDistance = VkBool32.True,
            imageCubeArray = supported.imageCubeArray,
            geometryShader = supported.geometryShader,
            tessellationShader = supported.tessellationShader,
            multiDrawIndirect = VkBool32.True,
            drawIndirectFirstInstance = supported.drawIndirectFirstInstance,
            depthClamp = VkBool32.True,
            depthBiasClamp = supported.depthBiasClamp,
            fillModeNonSolid = supported.fillModeNonSolid,
            samplerAnisotropy = supported.samplerAnisotropy,
            vertexPipelineStoresAndAtomics = supported.vertexPipelineStoresAndAtomics,
            fragmentStoresAndAtomics = supported.fragmentStoresAndAtomics,
            shaderSampledImageArrayDynamicIndexing = VkBool32.True,
            shaderImageGatherExtended = supported.shaderImageGatherExtended,
            shaderInt64 = VkBool32.True,
            textureCompressionBC = supported.textureCompressionBC,
            shaderStorageImageMultisample = supported.shaderStorageImageMultisample,
            independentBlend = supported.independentBlend,
            shaderInt16 = VkBool32.True,
        };
    }

    public static VkPhysicalDeviceVulkan11Features CreateFeatures11(
        ref VkPhysicalDeviceVulkan11Features supported
    )
    {
        if (!supported.storageBuffer16BitAccess)
        {
            throw new NotSupportedException(
                "Required Vulkan feature 'storageBuffer16BitAccess' is not supported by this device."
            );
        }
        if (!supported.shaderDrawParameters)
        {
            throw new NotSupportedException(
                "Required Vulkan feature 'shaderDrawParameters' is not supported by this device."
            );
        }
        return new VkPhysicalDeviceVulkan11Features()
        {
            multiview = supported.multiview,
            samplerYcbcrConversion = supported.samplerYcbcrConversion,
            shaderDrawParameters = VkBool32.True,
            storageBuffer16BitAccess = VkBool32.True,
        };
    }

    public static VkPhysicalDeviceVulkan12Features CreateFeatures12(
        ref VkPhysicalDeviceVulkan12Features supported
    )
    {
        if (!supported.drawIndirectCount)
        {
            throw new NotSupportedException(
                "Required Vulkan feature 'drawIndirectCount' is not supported by this device."
            );
        }
        if (!supported.descriptorIndexing)
        {
            throw new NotSupportedException(
                "Required Vulkan feature 'descriptorIndexing' is not supported by this device."
            );
        }
        if (!supported.shaderSampledImageArrayNonUniformIndexing)
        {
            throw new NotSupportedException(
                "Required Vulkan feature 'shaderSampledImageArrayNonUniformIndexing' is not supported by this device."
            );
        }
        if (!supported.descriptorBindingSampledImageUpdateAfterBind)
        {
            throw new NotSupportedException(
                "Required Vulkan feature 'descriptorBindingSampledImageUpdateAfterBind' is not supported by this device."
            );
        }
        if (!supported.descriptorBindingStorageImageUpdateAfterBind)
        {
            throw new NotSupportedException(
                "Required Vulkan feature 'descriptorBindingStorageImageUpdateAfterBind' is not supported by this device."
            );
        }
        if (!supported.descriptorBindingUpdateUnusedWhilePending)
        {
            throw new NotSupportedException(
                "Required Vulkan feature 'descriptorBindingUpdateUnusedWhilePending' is not supported by this device."
            );
        }
        if (!supported.descriptorBindingPartiallyBound)
        {
            throw new NotSupportedException(
                "Required Vulkan feature 'descriptorBindingPartiallyBound' is not supported by this device."
            );
        }
        if (!supported.descriptorBindingVariableDescriptorCount)
        {
            throw new NotSupportedException(
                "Required Vulkan feature 'descriptorBindingVariableDescriptorCount' is not supported by this device."
            );
        }
        if (!supported.runtimeDescriptorArray)
        {
            throw new NotSupportedException(
                "Required Vulkan feature 'runtimeDescriptorArray' is not supported by this device."
            );
        }
        if (!supported.scalarBlockLayout)
        {
            throw new NotSupportedException(
                "Required Vulkan feature 'scalarBlockLayout' is not supported by this device."
            );
        }
        if (!supported.uniformBufferStandardLayout)
        {
            throw new NotSupportedException(
                "Required Vulkan feature 'uniformBufferStandardLayout' is not supported by this device."
            );
        }
        if (!supported.timelineSemaphore)
        {
            throw new NotSupportedException(
                "Required Vulkan feature 'timelineSemaphore' is not supported by this device."
            );
        }
        if (!supported.bufferDeviceAddress)
        {
            throw new NotSupportedException(
                "Required Vulkan feature 'bufferDeviceAddress' is not supported by this device."
            );
        }
        return new VkPhysicalDeviceVulkan12Features()
        {
            samplerMirrorClampToEdge = VkBool32.True,
            drawIndirectCount = VkBool32.True, // required feature
            descriptorIndexing = VkBool32.True,
            shaderSampledImageArrayNonUniformIndexing = VkBool32.True,
            descriptorBindingSampledImageUpdateAfterBind = VkBool32.True,
            descriptorBindingStorageImageUpdateAfterBind = VkBool32.True,
            descriptorBindingUpdateUnusedWhilePending = VkBool32.True,
            descriptorBindingPartiallyBound = VkBool32.True,
            descriptorBindingVariableDescriptorCount = VkBool32.True,
            runtimeDescriptorArray = VkBool32.True,
            scalarBlockLayout = VkBool32.True,
            uniformBufferStandardLayout = VkBool32.True,
            hostQueryReset = supported.hostQueryReset, // enable if supported
            timelineSemaphore = VkBool32.True,
            bufferDeviceAddress = VkBool32.True,
            vulkanMemoryModel = supported.vulkanMemoryModel, // enable if supported
            vulkanMemoryModelDeviceScope = supported.vulkanMemoryModelDeviceScope, // enable if supported
        };
    }

    public static VkPhysicalDeviceVulkan13Features CreateFeatures13(
        ref VkPhysicalDeviceVulkan13Features supported
    )
    {
        if (!supported.subgroupSizeControl)
        {
            throw new NotSupportedException(
                "Required Vulkan feature 'subgroupSizeControl' is not supported by this device."
            );
        }
        if (!supported.synchronization2)
        {
            throw new NotSupportedException(
                "Required Vulkan feature 'synchronization2' is not supported by this device."
            );
        }
        if (!supported.dynamicRendering)
        {
            throw new NotSupportedException(
                "Required Vulkan feature 'dynamicRendering' is not supported by this device."
            );
        }
        if (!supported.maintenance4)
        {
            throw new NotSupportedException(
                "Required Vulkan feature 'maintenance4' is not supported by this device."
            );
        }
        return new VkPhysicalDeviceVulkan13Features()
        {
            shaderDemoteToHelperInvocation = supported.shaderDemoteToHelperInvocation, // enable if supported
            subgroupSizeControl = VkBool32.True,
            synchronization2 = VkBool32.True,
            dynamicRendering = VkBool32.True,
            maintenance4 = VkBool32.True,
        };
    }
}
