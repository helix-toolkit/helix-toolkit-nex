namespace HelixToolkit.Nex.Graphics.Vulkan
{
    internal partial class VulkanContext
    {
        private unsafe ResultCode InitPhysicalDevice()
        {
            using var t = _tracer.BeginScope(nameof(InitPhysicalDevice), nameof(VulkanContext));
            // Find physical device, setup queue's and create device.
            uint physicalDevicesCount = 0;
            InstanceApi.vkEnumeratePhysicalDevices(&physicalDevicesCount, null).CheckResult();

            if (physicalDevicesCount == 0)
            {
                throw new Exception("Vulkan: Failed to find GPUs with Vulkan support");
            }

            var physicalDevices = stackalloc VkPhysicalDevice[(int)physicalDevicesCount];
            InstanceApi.vkEnumeratePhysicalDevices(&physicalDevicesCount, physicalDevices)
                .CheckResult();

            var luidFilterActive = Config.RequiredDeviceLuid is { Length: 8 };
            _vkPhysicalDevice = FindBestDevice(
                _vkSurface,
                new ReadOnlySpan<VkPhysicalDevice>(physicalDevices, (int)physicalDevicesCount),
                Config,
                luidFilterActive ? Config.RequiredDeviceLuid : null
            );

            if (_vkPhysicalDevice.IsNull)
            {
                _logger.LogError("Vulkan: No suitable physical device found");
                return ResultCode.RuntimeError;
            }
            InstanceApi.vkGetPhysicalDeviceProperties(
                _vkPhysicalDevice,
                out VkPhysicalDeviceProperties properties
            );

            if (properties.apiVersion < Config.VulkanVersion)
            {
                _logger.LogError(
                    "Vulkan: The physical device does not support Vulkan 1.3 or higher."
                );
                return ResultCode.NotSupported;
            }
            if (properties.deviceName is not null)
            {
                DeviceName =
                    new VkUtf8ReadOnlyString(
                        new ReadOnlySpan<byte>(
                            properties.deviceName,
                            (int)VK.VK_MAX_PHYSICAL_DEVICE_NAME_SIZE
                        )
                    ).ToString() ?? string.Empty;
                DeviceName = DeviceName.TrimEnd('\0'); // Remove any trailing null characters
            }

            _logger.LogInformation(
                $"""
                Selected Graphics Card Info:
                ---------------------------
                Device ID: {properties.deviceID}
                API Version: {properties.apiVersion}
                Device Name: {DeviceName}
                Device Type: {properties.deviceType}
                ----------------------------
                """
            );
            DeviceQueues.GraphicsQueueFamilyIndex = HxVkUtils.FindQueueFamilyIndex(
                this,
                VkQueueFlags.Graphics
            );
            DeviceQueues.ComputeQueueFamilyIndex = HxVkUtils.FindQueueFamilyIndex(
                this,
                VkQueueFlags.Compute
            );
            DeviceQueues.TransferQueueFamilyIndex = HxVkUtils.FindQueueFamilyIndex(
                this,
                VkQueueFlags.Transfer
            );

            if (DeviceQueues.GraphicsQueueFamilyIndex == DeviceQueues.INVALID)
            {
                _logger.LogError("VK_QUEUE_GRAPHICS_BIT is not supported");
                return ResultCode.RuntimeError;
            }
            if (DeviceQueues.ComputeQueueFamilyIndex == DeviceQueues.INVALID)
            {
                _logger.LogError("VK_QUEUE_COMPUTE_BIT is not supported");
                return ResultCode.RuntimeError;
            }
            return ResultCode.Ok;
        }

        private unsafe ResultCode InitDevice()
        {
            using var t = _tracer.BeginScope(nameof(InitDevice), nameof(VulkanContext));
            InstanceApi
                .vkEnumerateDeviceExtensionProperties(_vkPhysicalDevice, out uint extensionCount)
                .CheckResult();
            var availableDeviceExtensions = new VkExtensionProperties[extensionCount];
            InstanceApi
                .vkEnumerateDeviceExtensionProperties(_vkPhysicalDevice, availableDeviceExtensions)
                .CheckResult();
            if (availableDeviceExtensions.Length > 0)
            {
                _supportedExtensions.Clear();
                foreach (var ext in availableDeviceExtensions)
                {
                    if (ext.extensionName is null)
                    {
                        continue;
                    }
                    _supportedExtensions.Add(new VkUtf8String(ext.extensionName).ToString()!);
                }
            }

            if (Config.EnableValidation)
            {
                var extName = new VkUtf8ReadOnlyString(
                    VK.VK_KHR_SYNCHRONIZATION_2_EXTENSION_NAME
                ).ToString();
                if (extName is not null && _supportedExtensions.Contains(extName))
                {
                    _deviceExtensions.Add(HxVkUtils.ToName(VK.VK_KHR_SYNCHRONIZATION_2_EXTENSION_NAME));
                }
                extName = new VkUtf8ReadOnlyString(
                    VK.VK_NV_DEVICE_DIAGNOSTIC_CHECKPOINTS_EXTENSION_NAME
                ).ToString();
                if (extName is not null && _supportedExtensions.Contains(extName))
                {
                    _deviceExtensions.Add(HxVkUtils.ToName(VK.VK_NV_DEVICE_DIAGNOSTIC_CHECKPOINTS_EXTENSION_NAME));
                    HasDiagnosticCheckPoints = true;
                    CheckpointType = CheckpointType.Nvidia;
                }
                string extDeviceFault = new VkUtf8ReadOnlyString(
                    VK.VK_EXT_DEVICE_FAULT_EXTENSION_NAME
                ).ToString()!;
                if (_supportedExtensions.Contains(extDeviceFault))
                {
                    _deviceExtensions.Add(HxVkUtils.ToName(VK.VK_EXT_DEVICE_FAULT_EXTENSION_NAME));
                    HasExtDeviceFault = true;
                }
            }

            // Enable VK_KHR_dynamic_rendering_local_read if available.
            // This allows pipeline barriers (input attachment reads) inside dynamic rendering.
            // NOTE: Requires Vortice.Vulkan bindings that include the feature struct.
            // Currently disabled until bindings are updated.
            {
                string khrDynamicRenderingLocalRead = new VkUtf8ReadOnlyString(
                    VK.VK_KHR_DYNAMIC_RENDERING_LOCAL_READ_EXTENSION_NAME
                ).ToString()!;
                if (_supportedExtensions.Contains(khrDynamicRenderingLocalRead))
                {
                    _deviceExtensions.Add(HxVkUtils.ToName(VK.VK_KHR_DYNAMIC_RENDERING_LOCAL_READ_EXTENSION_NAME));
                }
            }

            //var supportPresent = vkGetPhysicalDeviceWin32PresentationSupportKHR(PhysicalDevice, queueFamilies.graphicsFamily);
            VkDeviceQueueCreateInfo* queueCreateInfos = stackalloc VkDeviceQueueCreateInfo[3];
            float queuePriority = 1f;
            queueCreateInfos[0] = new VkDeviceQueueCreateInfo
            {
                queueFamilyIndex = DeviceQueues.GraphicsQueueFamilyIndex,
                queueCount = 1,
                pQueuePriorities = &queuePriority, // Priority for the graphics queue
            };
            queueCreateInfos[1] = new VkDeviceQueueCreateInfo
            {
                queueFamilyIndex = DeviceQueues.ComputeQueueFamilyIndex,
                queueCount = 1,
                pQueuePriorities = &queuePriority, // Priority for the compute queue
            };
            queueCreateInfos[2] = new VkDeviceQueueCreateInfo
            {
                queueFamilyIndex = DeviceQueues.TransferQueueFamilyIndex,
                queueCount = 1,
                pQueuePriorities = &queuePriority, // Priority for the transfer queue
            };

            // Deduplicate queue families - Vulkan requires unique queue family indices
            HashSet<uint32_t> uniqueQueueFamilies =
            [
                queueCreateInfos[0].queueFamilyIndex,
                queueCreateInfos[1].queueFamilyIndex,
            ];
            if (DeviceQueues.TransferQueueFamilyIndex != DeviceQueues.INVALID)
            {
                uniqueQueueFamilies.Add(queueCreateInfos[2].queueFamilyIndex);
            }
            // Rebuild queueCreateInfos with only unique families
            uint32_t numQueues = 0;
            foreach (var familyIndex in uniqueQueueFamilies)
            {
                queueCreateInfos[numQueues++] = new VkDeviceQueueCreateInfo
                {
                    queueFamilyIndex = familyIndex,
                    queueCount = 1,
                    pQueuePriorities = &queuePriority,
                };
            }

            // Get features and properties of the physical device and create the logical device
            VkPhysicalDeviceDynamicRenderingLocalReadFeatures localReadFeatures = new();

            VkPhysicalDeviceColorWriteEnableFeaturesEXT colorWriteFeatures = new()
            {
                pNext = &localReadFeatures,
            };
            VkPhysicalDeviceVulkan13Features features1_3 = new() { pNext = &colorWriteFeatures };
            VkPhysicalDeviceVulkan12Features features1_2 = new() { pNext = &features1_3 };
            VkPhysicalDeviceVulkan11Features features1_1 = new() { pNext = &features1_2 };

            VkPhysicalDeviceFeatures2 feature_1_0 = new() { pNext = &features1_1 };

            void** features_chain = &features1_2.pNext;

            _deviceExtensions.AddRange(Config.ExtensionsDevice);

            // Conditionally enable VK_KHR_external_memory_win32 for DirectX interop
            if (Config.EnableExternalMemoryWin32)
            {
                _deviceExtensions.Add(HxVkUtils.ToName(VK.VK_KHR_EXTERNAL_MEMORY_WIN32_EXTENSION_NAME));

                // D3D11 keyed-mutex synchronization is submitted through
                // VkWin32KeyedMutexAcquireReleaseInfoKHR; the structure is only valid when this
                // extension is enabled. Enable it when the driver advertises it so WinUI and other
                // NT-handle consumers can synchronize with the compositor.
                if (_supportedExtensions.Contains(Win32KeyedMutexExtension))
                {
                    _deviceExtensions.Add(HxVkUtils.ToName(VK.VK_KHR_WIN32_KEYED_MUTEX_EXTENSION_NAME));
                }
            }

            // The caller may also add the extension explicitly through Config.ExtensionsDevice.
            foreach (var extension in _deviceExtensions)
            {
                if (extension.ToString() == Win32KeyedMutexExtension)
                {
                    HasWin32KeyedMutex = true;
                    break;
                }
            }

            // Conditionally enable external-memory-fd extensions for Linux (Avalonia/EGL) interop
            if (Config.EnableExternalMemoryFd)
            {
                _deviceExtensions.Add(HxVkUtils.ToName(VK.VK_KHR_EXTERNAL_MEMORY_FD_EXTENSION_NAME));
                _deviceExtensions.Add(HxVkUtils.ToName(VK.VK_KHR_EXTERNAL_SEMAPHORE_FD_EXTENSION_NAME));

                // VK_EXT_external_memory_dma_buf is optional/best-effort: only enable it
                // when the physical device advertises support for it.
                string dmaBufExt = new VkUtf8ReadOnlyString(
                    VK.VK_EXT_EXTERNAL_MEMORY_DMA_BUF_EXTENSION_NAME
                ).ToString()!;
                if (_supportedExtensions.Contains(dmaBufExt))
                {
                    _deviceExtensions.Add(HxVkUtils.ToName(VK.VK_EXT_EXTERNAL_MEMORY_DMA_BUF_EXTENSION_NAME));
                    _logger.LogInformation(
                        "Enabled optional device extension VK_EXT_external_memory_dma_buf."
                    );
                }
                else
                {
                    _logger.LogInformation(
                        "VK_EXT_external_memory_dma_buf not supported by device; skipping (optional)."
                    );
                }
            }

            InstanceApi.vkGetPhysicalDeviceFeatures2(_vkPhysicalDevice, &feature_1_0);
            SupportsDynamicLocalRead = localReadFeatures.dynamicRenderingLocalRead == VK_BOOL.True;
            _logger.LogInformation(
                $"Physical device supports VK_KHR_dynamic_rendering_local_read: {SupportsDynamicLocalRead}"
            );
            feature_1_0 = new()
            {
                features = DeviceFeatures.CreateFeatures10(ref feature_1_0.features),
            };
            features1_1 = DeviceFeatures.CreateFeatures11(ref features1_1);
            features1_2 = DeviceFeatures.CreateFeatures12(ref features1_2);
            features1_3 = DeviceFeatures.CreateFeatures13(ref features1_3);

            feature_1_0.pNext = &features1_1;
            features1_1.pNext = &features1_2;
            features1_2.pNext = &features1_3;

            features1_3.pNext = &colorWriteFeatures;

            _vkFeatures10 = feature_1_0;
            _vkFeatures11 = features1_1;
            _vkFeatures12 = features1_2;
            _vkFeatures13 = features1_3;

            GraphicsSettings.SupportMeshShader = _vkFeatureMeshShader.meshShader;

            VkPhysicalDeviceVulkan13Properties deviceProps1_3 = new();
            VkPhysicalDeviceVulkan12Properties deviceProps1_2 = new() { pNext = &deviceProps1_3 };
            VkPhysicalDeviceVulkan11Properties deviceProps1_1 = new() { pNext = &deviceProps1_2 };
            VkPhysicalDeviceProperties2 deviceProps2 = new() { pNext = &deviceProps1_1 };
            InstanceApi.vkGetPhysicalDeviceProperties2(_vkPhysicalDevice, &deviceProps2);
            _vkPhysicalDeviceProperties2 = deviceProps2;
            _vkPhysicalDeviceVulkan11Properties = deviceProps1_1;
            _vkPhysicalDeviceVulkan12Properties = deviceProps1_2;
            _vkPhysicalDeviceVulkan13Properties = deviceProps1_3;

            VkPhysicalDeviceIDProperties idProperties = new();
            VkPhysicalDeviceProperties2 idProperties2 = new() { pNext = &idProperties };
            InstanceApi.vkGetPhysicalDeviceProperties2(_vkPhysicalDevice, &idProperties2);
            if (idProperties.deviceLUIDValid)
            {
                PhysicalDeviceLuid = new ReadOnlySpan<byte>(idProperties.deviceLUID, 8).ToArray();
            }

            VerifyRequiredDeviceExtensions();

            using var deviceExtensionNames = new VkStringArray(_deviceExtensions);

            VkDeviceCreateInfo deviceCreateInfo = new()
            {
                pNext = &feature_1_0,
                queueCreateInfoCount = numQueues,
                pQueueCreateInfos = queueCreateInfos,
                enabledExtensionCount = deviceExtensionNames.Length,
                ppEnabledExtensionNames = deviceExtensionNames,
                pEnabledFeatures = null,
            };

            InstanceApi.vkCreateDevice(_vkPhysicalDevice, &deviceCreateInfo, null, out _vkDevice)
                .CheckResult("Failed to create Vulkan Logical Device");
            DeviceApi = VK.GetApi(_vkInstance, _vkDevice);
            return ResultCode.Ok;
        }

        private void InitImmediateCommands()
        {
            using var t = _tracer.BeginScope(nameof(InitImmediateCommands), nameof(VulkanContext));
            DeviceApi.vkGetDeviceQueue(
                DeviceQueues.GraphicsQueueFamilyIndex,
                0,
                out GraphicsQueue.GraphicsQueue
            );
            DeviceApi.vkGetDeviceQueue(
                DeviceQueues.ComputeQueueFamilyIndex,
                0,
                out GraphicsQueue.ComputeQueue
            );

            // Get the transfer queue if a dedicated one is available
            if (DeviceQueues.TransferQueueFamilyIndex != DeviceQueues.INVALID)
            {
                DeviceApi.vkGetDeviceQueue(
                    DeviceQueues.TransferQueueFamilyIndex,
                    0,
                    out DeviceQueues.TransferQueue
                );
            }

            if (GraphicsSettings.EnableDebug)
            {
                this.SetDebugObjectName(
                    VkObjectType.Device,
                    (nuint)_vkDevice.Handle,
                    "[Vk.Device]: vkDevice"
                );
            }

            {
                _immediate = new VulkanImmediateCommands(
                    this,
                    DeviceQueues.GraphicsQueueFamilyIndex,
                    HasExtDeviceFault,
                    GraphicsQueueLock
                );
                _uploadImmediate = new VulkanImmediateCommands(
                    this,
                    DeviceQueues.GraphicsQueueFamilyIndex,
                    HasExtDeviceFault,
                    GraphicsQueueLock,
                    VulkanImmediateCommands.KUploadCommandBuffers
                );
            }
        }

        private unsafe void InitPipelineCache()
        {
            using var t = _tracer.BeginScope(nameof(InitPipelineCache), nameof(VulkanContext));
            VkPipelineCacheCreateInfo ci = new()
            {
                flags = VkPipelineCacheCreateFlags.None,
                initialDataSize = (uint)Config.PipelineCacheDataSize,
                pInitialData = (void*)Config.PipelineCacheData,
            };
            DeviceApi.vkCreatePipelineCache(&ci, null, out _pipelineCache);
        }

        private void InitVma()
        {
            if (Config.EnableVma)
            {
                _vma = HxVkUtils.CreateVmaAllocator(
                    _vkPhysicalDevice,
                    _vkDevice,
                    _vkInstance,
                    Config.VulkanVersion
                );
                HxDebug.Assert(_vma.IsNotNull);
            }
        }

        /// <summary>
        /// Probes the physical device memory types for <c>VK_MEMORY_PROPERTY_LAZILY_ALLOCATED_BIT</c>
        /// support and sets <see cref="GraphicsSettings.SupportsMemorylessAttachments"/> accordingly.
        /// Defaults to <c>false</c> if the probe fails or throws.
        /// </summary>
        private unsafe void ProbeMemorylessAttachmentSupport()
        {
            try
            {
                VkPhysicalDeviceMemoryProperties2 memProperties = new();
                InstanceApi.vkGetPhysicalDeviceMemoryProperties2(_vkPhysicalDevice, &memProperties);

                for (uint i = 0; i < memProperties.memoryProperties.memoryTypeCount; i++)
                {
                    var flags = memProperties.memoryProperties.memoryTypes[(int)i].propertyFlags;
                    if ((flags & VK.VK_MEMORY_PROPERTY_LAZILY_ALLOCATED_BIT) != 0)
                    {
                        SupportsMemorylessAttachments = true;
                        return;
                    }
                }

                SupportsMemorylessAttachments = false;
            }
            catch
            {
                SupportsMemorylessAttachments = false;
            }
        }

        private unsafe ResultCode InitDefaultTextureSampler()
        {
            using var t = _tracer.BeginScope(
                nameof(InitDefaultTextureSampler),
                nameof(VulkanContext)
            );
            {
                uint32_t pixel = 0xFF000000;
                var result = CreateTexture(
                    new TextureDesc
                    {
                        Format = Format.RGBA_UN8,
                        Dimensions = new(1, 1, 1),
                        Usage = TextureUsageBits.Sampled | TextureUsageBits.Storage,
                        Data = (nint)(void*)&pixel,
                        DataSize = sizeof(uint32_t), // 1x1 pixel RGBA
                    },
                    out var texture,
                    "Dummy 1x1 (black)"
                );
                if (result != ResultCode.Ok)
                {
                    return result;
                }
                _dummyTexture = texture;
                HxDebug.Assert(
                    TexturesPool.Count == 1,
                    "Dummy texture should be created successfully"
                );
            }

            {
                HxDebug.Assert(SamplersPool.Count == 0);
                var result = CreateSampler(
                    new VkSamplerCreateInfo
                    {
                        magFilter = VK.VK_FILTER_LINEAR,
                        minFilter = VK.VK_FILTER_LINEAR,
                        mipmapMode = VK.VK_SAMPLER_MIPMAP_MODE_LINEAR,
                        addressModeU = VK.VK_SAMPLER_ADDRESS_MODE_REPEAT,
                        addressModeV = VK.VK_SAMPLER_ADDRESS_MODE_REPEAT,
                        addressModeW = VK.VK_SAMPLER_ADDRESS_MODE_REPEAT,
                        anisotropyEnable = VK_BOOL.False,
                        compareEnable = VK_BOOL.False,
                        compareOp = VK.VK_COMPARE_OP_ALWAYS,
                        minLod = 0.0f,
                        maxLod = (Constants.MAX_MIP_LEVELS - 1),
                        borderColor = VK.VK_BORDER_COLOR_INT_OPAQUE_BLACK,
                        unnormalizedCoordinates = VK_BOOL.False,
                    },
                    Format.Invalid,
                    out var sampler,
                    "Sampler: default"
                );
                if (result != ResultCode.Ok)
                {
                    return result;
                }
                _defaultSampler = new SamplerResource(this, sampler);
                HxDebug.Assert(
                    SamplersPool.Count == 1,
                    "Default sampler should be created successfully"
                );
            }
            return ResultCode.Ok;
        }

        private unsafe void InitDescriptorSets()
        {
            using var t = _tracer.BeginScope(nameof(InitDescriptorSets), nameof(VulkanContext));
            GrowDescriptorPool(CurrentMaxTextures, CurrentMaxSamplers, TexturesPool.GetSnapshot());
            QuerySurfaceCapabilities();
            var bindings = stackalloc VkDescriptorSetLayoutBinding[Constants.MAX_COLOR_ATTACHMENTS];
            for (uint32_t i = 0; i < Constants.MAX_COLOR_ATTACHMENTS; i++)
            {
                bindings[i] = HxVkUtils.GetDSLBinding(
                    i,
                    VK.VK_DESCRIPTOR_TYPE_INPUT_ATTACHMENT,
                    1,
                    VK.VK_SHADER_STAGE_FRAGMENT_BIT
                );
            }

            var limits = GetVkPhysicalDeviceProperties().limits;
            VkDescriptorSetLayoutCreateInfo dslci = new()
            {
                flags = VK.VK_DESCRIPTOR_SET_LAYOUT_CREATE_PUSH_DESCRIPTOR_BIT,
                bindingCount = Math.Min(
                    Constants.MAX_COLOR_ATTACHMENTS,
                    limits.maxPerStageDescriptorInputAttachments
                ),
                pBindings = bindings,
            };
            VkDescriptorSetLayout dslInputAttachmentLayout;
            DeviceApi.vkCreateDescriptorSetLayout(&dslci, null, &dslInputAttachmentLayout)
                .CheckResult();
            _dslInputAttachments = dslInputAttachmentLayout;
            this.SetDebugObjectName(
                VK.VK_OBJECT_TYPE_DESCRIPTOR_SET_LAYOUT,
                (nuint)dslInputAttachmentLayout.Handle,
                "Descriptor Set Layout: VulkanContext::dslInputAttachments"
            );
        }

        private unsafe VkPhysicalDevice FindBestDevice(
            VkSurfaceKHR surface,
            ReadOnlySpan<VkPhysicalDevice> devices,
            VulkanContextConfig config,
            byte[]? requiredLuid = null
        )
        {
            List<string>? availableLuids = requiredLuid is not null ? new() : null;
            byte* luidCopyBuffer = stackalloc byte[8];

            Dictionary<VkPhysicalDeviceType, uint> bestDeviceByType = new((int)devices.Length);
            VkPhysicalDevice selectedDevice = VkPhysicalDevice.Null;

            for (uint i = 0; i < devices.Length; i++)
            {
                var candidate = devices[(int)i];

                if (!IsDeviceSuitable(candidate, surface))
                    continue;

                // When LUID filtering is active, query VkPhysicalDeviceIDProperties and skip non-matching devices
                if (requiredLuid is not null)
                {
                    VkPhysicalDeviceIDProperties idProps = new();
                    VkPhysicalDeviceProperties2 props2 = new() { pNext = &idProps };
                    InstanceApi.vkGetPhysicalDeviceProperties2(candidate, &props2);

                    byte* luidPtr = idProps.deviceLUID;
                    for (int j = 0; j < 8; j++)
                        luidCopyBuffer[j] = luidPtr[j];

                    ReadOnlySpan<byte> deviceLuidSpan = new(luidCopyBuffer, 8);
                    availableLuids!.Add(Convert.ToHexString(deviceLuidSpan));

                    if (!idProps.deviceLUIDValid)
                    {
                        continue;
                    }
                    if (LuidMatches(deviceLuidSpan, requiredLuid!))
                    {
                        selectedDevice = candidate;
                        break;
                    }
                    continue;
                }

                InstanceApi.vkGetPhysicalDeviceProperties(
                    candidate,
                    out VkPhysicalDeviceProperties checkProperties
                );

                bestDeviceByType[checkProperties.deviceType] = i;
            }
            if (selectedDevice.IsNotNull)
            {
                _logger.LogInformation(
                    $"Selected physical device based on LUID match. Device LUID: {Convert.ToHexString(requiredLuid!)}"
                );
                return selectedDevice;
            }
            if (requiredLuid is not null)
            {
                _logger.LogError(
                    $"Vulkan: No physical device matches the required LUID '{Convert.ToHexString(requiredLuid!)}'. "
                        + $"Available device LUIDs: [{string.Join(", ", availableLuids!)}]"
                );
                return VkPhysicalDevice.Null;
            }
            if (
                !config.ForceIntegratedGPU
                && bestDeviceByType.ContainsKey(VkPhysicalDeviceType.DiscreteGpu)
            )
            {
                _logger.LogInformation("Selected discrete GPU.");
                selectedDevice = devices[(int)bestDeviceByType[VkPhysicalDeviceType.DiscreteGpu]];
            }
            else if (bestDeviceByType.ContainsKey(VkPhysicalDeviceType.IntegratedGpu))
            {
                _logger.LogInformation("Selected integrated GPU.");
                selectedDevice = devices[(int)bestDeviceByType[VkPhysicalDeviceType.IntegratedGpu]];
            }
            else if (bestDeviceByType.ContainsKey(VkPhysicalDeviceType.VirtualGpu))
            {
                _logger.LogInformation("Selected virtual GPU.");
                selectedDevice = devices[(int)bestDeviceByType[VkPhysicalDeviceType.VirtualGpu]];
            }
            else if (bestDeviceByType.ContainsKey(VkPhysicalDeviceType.Cpu))
            {
                _logger.LogInformation("Selected CPU device.");
                selectedDevice = devices[(int)bestDeviceByType[VkPhysicalDeviceType.Cpu]];
            }

            return selectedDevice;
        }
    }
}
