namespace HelixToolkit.Nex.Graphics.Vulkan;

internal sealed class VulkanSwapchain : IDisposable
{
    private static readonly ILogger _logger = LogManager.Create<VulkanSwapchain>();

    private readonly VulkanContext _ctx;
    private readonly VkDeviceApi _deviceApi;
    private readonly VkQueue _graphicsQueue;
    private uint32_t _currentImageIndex = 0; // [0...numSwapchainImages_)
    private bool _getNextImage = true;
    private VkSwapchainKHR _swapchain = VkSwapchainKHR.Null;

    public uint32_t Width { get; private set; }
    public uint32_t Height { get; private set; }

    public uint32_t NumSwapchainImages { get; private set; } = 0;
    public uint32_t CurrentImageIndex => _currentImageIndex;
    public uint64_t CurrentFrameIndex { get; private set; } = 0;

    public VkSurfaceFormatKHR SurfaceFormat { get; }

    public readonly TextureHandle[] SwapchainTextures = new TextureHandle[
        GraphicsSettings.MaxNumSwapChains
    ];
    public readonly VkSemaphore[] AcquireSemaphore = new VkSemaphore[
        GraphicsSettings.MaxNumSwapChains
    ];
    public readonly VkSemaphore[] RenderCompleteSemaphore = new VkSemaphore[
        GraphicsSettings.MaxNumSwapChains
    ];
    public readonly VkFence[] PresentFence = new VkFence[GraphicsSettings.MaxNumSwapChains];
    public readonly uint64_t[] TimelineWaitValues = new uint64_t[GraphicsSettings.MaxNumSwapChains];

    /// <summary>
    /// Whether the surface changed so that this swapchain has no more images to acquire. It has to be
    /// recreated.
    /// </summary>
    public bool OutOfDate { get; private set; }

    /// <summary>
    /// Whether an image was acquired that is not presented yet. Commands may refer to it.
    /// </summary>
    public bool HasAcquiredImage => !_getNextImage;

    public bool Valid =>
        _swapchain != VkSwapchainKHR.Null && SurfaceFormat.format != VK.VK_FORMAT_UNDEFINED;

    /// <summary>
    /// Creates the swapchain. It is not <see cref="Valid"/> if the surface has no area, which is the
    /// case for a minimized window.
    /// </summary>
    public VulkanSwapchain(VulkanContext ctx, uint32_t width, uint32_t height)
    {
        this._ctx = ctx;
        Width = width;
        Height = height;
        _deviceApi = ctx.DeviceApi;
        SurfaceFormat = ChooseSwapSurfaceFormat(
            ctx.DeviceSurfaceFormats,
            ctx.Config.SwapchainRequestedColorSpace,
            ctx.HasExtSwapchainColorspace
        );
        _graphicsQueue = ctx.GraphicsQueue.GraphicsQueue;

        // Initialize swapchain textures and semaphores
        for (int i = 0; i < GraphicsSettings.MaxNumSwapChains; i++)
        {
            SwapchainTextures[i] = TextureHandle.Null;
            AcquireSemaphore[i] = VkSemaphore.Null;
            RenderCompleteSemaphore[i] = VkSemaphore.Null;
            PresentFence[i] = VkFence.Null;
            TimelineWaitValues[i] = 0;
        }

        try
        {
            CreateSwapchain(ctx.Config.PreferredPresentMode).CheckResult();
        }
        catch
        {
            Dispose(); // A surface can only have one swapchain, so a leaked one blocks the next attempt
            throw;
        }
    }

    private VkResult CreateSwapchain(VkPresentModeKHR? forcedPresentMode = null)
    {
        HxDebug.Assert(
            SurfaceFormat.format != VK.VK_FORMAT_UNDEFINED,
            "Invalid swapchain surface format. Ensure that the surface is created and the format is supported by the device."
        );
        HxDebug.Assert(Width > 0 && Height > 0, "Swapchain dimensions must be greater than zero.");
        HxDebug.Assert(
            _ctx.VkSurface != VkSurfaceKHR.Null,
            "Vulkan surface must be created before creating the swapchain."
        );
        var queueFamilySupportsPresentation = VK_BOOL.False;
        unsafe
        {
            _ctx.InstanceApi.vkGetPhysicalDeviceSurfaceSupportKHR(
                    _ctx.GetVkPhysicalDevice(),
                    _ctx.DeviceQueues.GraphicsQueueFamilyIndex,
                    _ctx.VkSurface,
                    &queueFamilySupportsPresentation
                )
                .CheckResult();
            HxDebug.Assert(
                queueFamilySupportsPresentation == VK_BOOL.True,
                "The queue family used with the swapchain does not support presentation"
            );
            var chooseSwapImageCount = new Func<VkSurfaceCapabilitiesKHR, uint32_t>(
                (caps) =>
                {
                    uint32_t desired = caps.minImageCount + 1;
                    bool exceeded = caps.maxImageCount > 0 && desired > caps.maxImageCount;
                    desired = exceeded ? caps.maxImageCount : desired;
                    if (desired > GraphicsSettings.MaxNumSwapChains)
                    {
                        desired = GraphicsSettings.MaxNumSwapChains;
                    }
                    return desired;
                }
            );

            var chooseSwapPresentMode = new Func<IReadOnlyList<VkPresentModeKHR>, VkPresentModeKHR>(
                modes =>
                {
                    if (forcedPresentMode.HasValue)
                    {
                        if (modes.Contains(forcedPresentMode.Value))
                        {
                            return forcedPresentMode.Value;
                        }
                        else
                        {
                            _logger.LogWarning(
                                "Forced present mode {0} is not supported by the device. Falling back to default present mode selection.",
                                forcedPresentMode.Value
                            );
                        }
                    }
                    if (SystemInfo.IsLinuxPlatform() || SystemInfo.IsArmArchitecture())
                    {
                        if (modes.Contains(VkPresentModeKHR.Fifo))
                        {
                            return VkPresentModeKHR.Fifo;
                        }
                        if (modes.Contains(VkPresentModeKHR.Immediate))
                        {
                            return VkPresentModeKHR.Immediate;
                        }
                    }

                    if (modes.Contains(VkPresentModeKHR.FifoRelaxed))
                    {
                        return VkPresentModeKHR.FifoRelaxed;
                    }
                    if (modes.Contains(VkPresentModeKHR.Fifo))
                    {
                        return VkPresentModeKHR.Fifo;
                    }
                    if (modes.Contains(VkPresentModeKHR.Mailbox))
                    {
                        return VkPresentModeKHR.Mailbox;
                    }
                    return VkPresentModeKHR.Fifo;
                }
            );

            VkSurfaceCapabilitiesKHR caps = new();
            VkFormatProperties2 props = new();
            unsafe
            {
                _ctx.InstanceApi.vkGetPhysicalDeviceSurfaceCapabilitiesKHR(
                        _ctx.GetVkPhysicalDevice(),
                        _ctx.VkSurface,
                        &caps
                    )
                    .CheckResult();
                _ctx.InstanceApi.vkGetPhysicalDeviceFormatProperties2(
                    _ctx.GetVkPhysicalDevice(),
                    SurfaceFormat.format,
                    &props
                );
            }

            Width = Math.Min(Width, caps.currentExtent.width);
            Height = Math.Min(Height, caps.currentExtent.height);
            if (Width == 0 || Height == 0)
            {
                return VkResult.Success; // Minimized: Vulkan does not allow a swapchain without area
            }

            var chooseUsageFlags = new Func<
                VkSurfaceCapabilitiesKHR,
                VkFormatProperties2,
                VkFormat,
                VkImageUsageFlags
            >(
                (caps, props, format) =>
                {
                    VkImageUsageFlags usageFlags =
                        VK.VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT
                        | VK.VK_IMAGE_USAGE_TRANSFER_DST_BIT
                        | VK.VK_IMAGE_USAGE_TRANSFER_SRC_BIT;

                    var isStorageSupported = caps.supportedUsageFlags.HasAllFlags(
                        VK.VK_IMAGE_USAGE_STORAGE_BIT
                    );
                    var isTilingOptimalSupported =
                        props.formatProperties.optimalTilingFeatures.HasAllFlags(
                            VK.VK_FORMAT_FEATURE_STORAGE_IMAGE_BIT
                        );

                    if (isStorageSupported && isTilingOptimalSupported)
                    {
                        usageFlags |= VK.VK_IMAGE_USAGE_STORAGE_BIT;
                    }

                    return usageFlags;
                }
            );
            var usageFlags = chooseUsageFlags(caps, props, SurfaceFormat.format);
            var isCompositeAlphaOpaqueSupported =
                _ctx.DeviceSurfaceCapabilities.supportedCompositeAlpha.HasAllFlags(
                    VK.VK_COMPOSITE_ALPHA_OPAQUE_BIT_KHR
                );
            var graphicsQueueFamilyIndex = _ctx.DeviceQueues.GraphicsQueueFamilyIndex;
            VkSurfaceCapabilitiesKHR capabilities = new();
            _ctx.InstanceApi.vkGetPhysicalDeviceSurfaceCapabilitiesKHR(
                    _ctx.VkPhysicalDevice,
                    _ctx.VkSurface,
                    &capabilities
                )
                .CheckResult();
            var presentMode = chooseSwapPresentMode(_ctx.DevicePresentModes);
            _logger.LogInformation("Chosen swapchain present mode: {0}", presentMode);

            var pmci = new VkSwapchainPresentModesCreateInfoKHR
            {
                presentModeCount = 1,
                pPresentModes = &presentMode,
            };
            VkSwapchainCreateInfoKHR ci = new()
            {
                surface = _ctx.VkSurface,
                minImageCount = chooseSwapImageCount(_ctx.DeviceSurfaceCapabilities),
                imageFormat = SurfaceFormat.format,
                imageColorSpace = SurfaceFormat.colorSpace,
                imageExtent = new VkExtent2D(Width, Height),
                imageArrayLayers = 1,
                imageUsage = usageFlags,
                imageSharingMode = VK.VK_SHARING_MODE_EXCLUSIVE,
                queueFamilyIndexCount = 1,
                pQueueFamilyIndices = &graphicsQueueFamilyIndex,
                compositeAlpha = isCompositeAlphaOpaqueSupported
                    ? VK.VK_COMPOSITE_ALPHA_OPAQUE_BIT_KHR
                    : VK.VK_COMPOSITE_ALPHA_INHERIT_BIT_KHR,
                presentMode = presentMode,
                clipped = VK_BOOL.True,
                oldSwapchain = VkSwapchainKHR.Null,
                preTransform = _ctx.DeviceSurfaceCapabilities.currentTransform,
                pNext = _ctx.HasKHRSwapchainMaintenance1 ? &pmci : null,
            };
            VkSwapchainKHR sc = VkSwapchainKHR.Null;
            _deviceApi.vkCreateSwapchainKHR(&ci, null, &sc).CheckResult();
            HxDebug.Assert(
                sc.IsNotNull,
                "Failed to create swapchain. Ensure that the surface is created and the format is supported by the device."
            );
            if (sc.IsNull)
            {
                _logger.LogError(
                    "Failed to create swapchain. Ensure that the surface is created and the format is supported by the device."
                );
                return VkResult.ErrorInitializationFailed;
            }
            _swapchain = sc;

            if (_ctx.HasExtHdrMetadata)
            {
                VkHdrMetadataEXT metadata = new()
                {
                    displayPrimaryRed = new VkXYColorEXT() { x = 0.680f, y = 0.320f },
                    displayPrimaryGreen = new VkXYColorEXT() { x = 0.265f, y = 0.690f },
                    displayPrimaryBlue = new VkXYColorEXT() { x = 0.150f, y = 0.060f },
                    whitePoint = new VkXYColorEXT() { x = 0.3127f, y = 0.3290f },
                    maxLuminance = 80.0f,
                    minLuminance = 0.001f,
                    maxContentLightLevel = 2000.0f,
                    maxFrameAverageLightLevel = 500.0f,
                };
                _deviceApi.vkSetHdrMetadataEXT(1, &sc, &metadata);
            }

            var swapchainImages = stackalloc VkImage[(int)GraphicsSettings.MaxNumSwapChains];
            uint numScImages = 0;
            _deviceApi.vkGetSwapchainImagesKHR(_swapchain, &numScImages, null).CheckResult();
            numScImages = Math.Min(numScImages, GraphicsSettings.MaxNumSwapChains);
            if (numScImages > GraphicsSettings.MaxNumSwapChains)
            {
                HxDebug.Assert(numScImages <= GraphicsSettings.MaxNumSwapChains);
                numScImages = GraphicsSettings.MaxNumSwapChains;
            }
            _deviceApi.vkGetSwapchainImagesKHR(_swapchain, &numScImages, swapchainImages)
                .CheckResult();

            HxDebug.Assert(numScImages > 0);

            NumSwapchainImages = numScImages;

            // create images, image views and framebuffers
            for (uint32_t i = 0; i < NumSwapchainImages; i++)
            {
                AcquireSemaphore[i] = _ctx.CreateSemaphore("Semaphore: swapchain-acquire");
                RenderCompleteSemaphore[i] = _ctx.CreateSemaphore(
                    "Semaphore: swapchain-render-complete"
                );

                VulkanImage image = new(
                    _ctx,
                    swapchainImages[i],
                    usageFlags,
                    new VkExtent3D
                    {
                        width = Width,
                        height = Height,
                        depth = 1,
                    },
                    VK.VK_IMAGE_TYPE_2D,
                    SurfaceFormat.format,
                    isDepthFormat: false,
                    isStencilFormat: false,
                    true,
                    false,
                    debugName: $"Swapchain_Img_{i}"
                );

                image.ImageView = image.CreateImageView(
                    VK.VK_IMAGE_VIEW_TYPE_2D,
                    SurfaceFormat.format,
                    VK.VK_IMAGE_ASPECT_COLOR_BIT,
                    0,
                    VK.VK_REMAINING_MIP_LEVELS,
                    0,
                    1,
                    $"Swapchain_Img_{i}"
                );
                SwapchainTextures[i] = _ctx.TexturesPool.Create(image);
            }
        }
        return VkResult.Success;
    }

    public ResultCode Resize(uint32_t newWidth, uint32_t newHeight)
    {
        if (newWidth == Width && newHeight == Height)
        {
            return ResultCode.Ok; // No resize needed
        }
        Width = newWidth;
        Height = newHeight;
        foreach (var handle in SwapchainTextures)
        {
            _ctx.Destroy(handle);
        }
        unsafe
        {
            _deviceApi.vkDestroySwapchainKHR(_swapchain, null);

            for (int i = 0; i < (int)NumSwapchainImages; i++)
            {
                _deviceApi.vkDestroySemaphore(AcquireSemaphore[i], null);
                AcquireSemaphore[i] = VkSemaphore.Null;
                _deviceApi.vkDestroySemaphore(RenderCompleteSemaphore[i], null);
                RenderCompleteSemaphore[i] = VkSemaphore.Null;
            }
        }
        _swapchain = VkSwapchainKHR.Null;
        // Recreate the swapchain with the new dimensions
        return CreateSwapchain(_ctx.Config.PreferredPresentMode) == VkResult.Success
            ? ResultCode.Ok
            : ResultCode.RuntimeError;
    }

    public ResultCode Present(VkSemaphore waitSemaphore)
    {
        unsafe
        {
            if (_ctx.HasExtSwapchainMaintenance1)
            {
                if (PresentFence[_currentImageIndex].IsNull)
                {
                    PresentFence[_currentImageIndex] = _ctx.CreateFence(
                        $"Fence: present-fence [{_currentImageIndex}]"
                    );
                }
                else
                {
                    // Reset only now that the present signals it again: GetCurrentTexture is repeated
                    // when it fails, and would then wait for a fence nobody signals.
                    var fence = PresentFence[_currentImageIndex];
                    _deviceApi.vkResetFences(1, &fence).CheckResult();
                }
            }
            VkFence presentFence = PresentFence[_currentImageIndex];
            VkSwapchainKHR swapchain_1 = _swapchain;
            var idx = _currentImageIndex;

            VkSwapchainPresentFenceInfoKHR fenceInfo = new()
            {
                swapchainCount = 1,
                pFences = &presentFence,
            };
            VkPresentInfoKHR pi = new()
            {
                pNext = _ctx.HasExtSwapchainMaintenance1 ? &fenceInfo : null,
                waitSemaphoreCount = 1,
                pWaitSemaphores = &waitSemaphore,
                swapchainCount = 1u,
                pSwapchains = &swapchain_1,
                pImageIndices = &idx,
            };

            // The graphics queue is shared with submits from background upload threads.
            VkResult r;
            lock (_ctx.GraphicsQueueLock)
            {
                r = _deviceApi.vkQueuePresentKHR(_graphicsQueue, &pi);
            }
            HxDebug.Assert(
                r == VK.VK_SUCCESS || r == VK.VK_SUBOPTIMAL_KHR || r == VK.VK_ERROR_OUT_OF_DATE_KHR
            );

            // Ready to call acquireNextImage() on the next getCurrentVulkanTexture();
            _getNextImage = true;
            CurrentFrameIndex++;

            return ResultCode.Ok;
        }
    }

    public VkImage GetCurrentVkImage()
    {
        if (_currentImageIndex < NumSwapchainImages)
        {
            var tex = _ctx.TexturesPool.Get(SwapchainTextures[_currentImageIndex]);
            HxDebug.Assert(tex is not null && tex.Valid, "Current swapchain texture is not valid.");
            return tex!.Image;
        }
        return VkImage.Null;
    }

    public VkImageView GetCurrentVkImageView()
    {
        if (_currentImageIndex < NumSwapchainImages)
        {
            var tex = _ctx.TexturesPool.Get(SwapchainTextures[_currentImageIndex]);
            HxDebug.Assert(tex is not null && tex.Valid, "Current swapchain texture is not valid.");
            return tex!.ImageView;
        }
        return VkImageView.Null;
    }

    public static VkSurfaceFormatKHR ChooseSwapSurfaceFormat(
        IReadOnlyList<VkSurfaceFormatKHR> formats,
        in ColorSpace requestedColorSpace,
        bool hasSwapchainColorspaceExt
    )
    {
        HxDebug.Assert(formats.Count > 0);

        var isNativeSwapChainBGR = new Func<IReadOnlyList<VkSurfaceFormatKHR>, bool>(
            (formats) =>
            {
                foreach (var fmt in formats)
                {
                    // The preferred format should be the one which is closer to the beginning of the formats
                    // container. If BGR is encountered earlier, it should be picked as the format of choice. If RGB
                    // happens to be earlier, take it.
                    if (
                        fmt.format == VK.VK_FORMAT_R8G8B8A8_UNORM
                        || fmt.format == VK.VK_FORMAT_R8G8B8A8_SRGB
                        || fmt.format == VK.VK_FORMAT_A2R10G10B10_UNORM_PACK32
                    )
                    {
                        return false;
                    }
                    if (
                        fmt.format == VK.VK_FORMAT_B8G8R8A8_UNORM
                        || fmt.format == VK.VK_FORMAT_B8G8R8A8_SRGB
                        || fmt.format == VK.VK_FORMAT_A2B10G10R10_UNORM_PACK32
                    )
                    {
                        return true;
                    }
                }
                return false;
            }
        );

        var colorSpaceToVkSurfaceFormat = new Func<ColorSpace, bool, bool, VkSurfaceFormatKHR>(
            (colorSpace, isBGR, hasSwapChainColorspaceExt) =>
            {
                switch (colorSpace)
                {
                    case ColorSpace.SRGB_LINEAR:
                        // the closest thing to sRGB linear
                        return new VkSurfaceFormatKHR()
                        {
                            format = isBGR
                                ? VK.VK_FORMAT_B8G8R8A8_UNORM
                                : VK.VK_FORMAT_R8G8B8A8_UNORM,
                            colorSpace = VK.VK_COLOR_SPACE_BT709_LINEAR_EXT,
                        };
                    case ColorSpace.SRGB_EXTENDED_LINEAR:
                    {
                        if (hasSwapchainColorspaceExt)
                            return new VkSurfaceFormatKHR()
                            {
                                format = VK.VK_FORMAT_R16G16B16A16_SFLOAT,
                                colorSpace = VK.VK_COLOR_SPACE_EXTENDED_SRGB_LINEAR_EXT,
                            };
                        goto case ColorSpace.HDR10; // fall through to HDR10 case
                    }
                    case ColorSpace.HDR10:
                        if (hasSwapchainColorspaceExt)
                            return new VkSurfaceFormatKHR()
                            {
                                format = isBGR
                                    ? VK.VK_FORMAT_A2B10G10R10_UNORM_PACK32
                                    : VK.VK_FORMAT_A2R10G10B10_UNORM_PACK32,
                                colorSpace = VK.VK_COLOR_SPACE_HDR10_ST2084_EXT,
                            };
                        goto case ColorSpace.SRGB_NONLINEAR; // fall through to default case
                    case ColorSpace.SRGB_NONLINEAR:
                    default:
                        // default to normal sRGB non linear.
                        return new VkSurfaceFormatKHR()
                        {
                            format = isBGR
                                ? VK.VK_FORMAT_B8G8R8A8_SRGB
                                : VK.VK_FORMAT_R8G8B8A8_SRGB,
                            colorSpace = VK.VK_COLOR_SPACE_SRGB_NONLINEAR_KHR,
                        };
                }
            }
        );

        VkSurfaceFormatKHR preferred = colorSpaceToVkSurfaceFormat(
            requestedColorSpace,
            isNativeSwapChainBGR(formats),
            hasSwapchainColorspaceExt
        );

        foreach (var fmt in formats)
        {
            if (fmt.format == preferred.format && fmt.colorSpace == preferred.colorSpace)
            {
                return fmt;
            }
        }

        // if we can't find a matching format and color space, fallback on matching only format
        foreach (var fmt in formats)
        {
            if (fmt.format == preferred.format)
            {
                return fmt;
            }
        }

        _logger.LogWarning(
            "Could not find a native swap chain format that matched our designed swapchain format. Defaulting to first supported format."
        );

        return formats[0];
    }

    /// <summary>
    /// Acquires the next image, unless the current one was not presented yet.
    /// </summary>
    /// <returns>
    /// The image, or <see cref="TextureHandle.Null"/> if none was acquired. See <see cref="OutOfDate"/>.
    /// </returns>
    public TextureHandle GetCurrentTexture()
    {
        if (OutOfDate)
        {
            return TextureHandle.Null;
        }
        unsafe
        {
            if (_getNextImage)
            {
                if (PresentFence[_currentImageIndex].IsNotNull)
                {
                    var fence = PresentFence[_currentImageIndex];
                    // Wait for the previous present operation to finish before acquiring the next image
                    // This is necessary to ensure that the image is ready for use
                    // VK_EXT_swapchain_maintenance1: wait for the fence associated with the current image index
                    VulkanWait.ForFences(_deviceApi, 1, &fence);
                }
                var semaphore = _ctx.TimelineSemaphore;
                {
                    var waitValue = TimelineWaitValues[_currentImageIndex];

                    VkSemaphoreWaitInfo waitInfo = new()
                    {
                        semaphoreCount = 1,
                        pSemaphores = &semaphore,
                        pValues = &waitValue,
                    };
                    // Wait for the timeline semaphore to be sign

                    VulkanWait.ThrowIfFailed(
                        _deviceApi.vkWaitSemaphores(&waitInfo, VulkanWait.TimeoutNanoseconds)
                    );
                    ref VkSemaphore acquireSemaphore = ref AcquireSemaphore[_currentImageIndex];
                    VkResult r = _deviceApi.vkAcquireNextImageKHR(
                        _swapchain,
                        VulkanWait.TimeoutNanoseconds,
                        acquireSemaphore,
                        VkFence.Null,
                        out var imageIndex
                    );
                    if (r == VkResult.Timeout || r == VkResult.ErrorDeviceLost)
                    {
                        VulkanWait.ThrowIfFailed(r);
                    }
                    if (r != VkResult.Success && r != VkResult.SuboptimalKHR)
                    {
                        // No image was acquired and the semaphore is not signaled. Rendering to any
                        // image now would reuse the semaphores of one that is still being presented.
                        OutOfDate = r == VkResult.ErrorOutOfDateKHR;
                        HxDebug.Assert(OutOfDate, $"Failed to acquire a swapchain image: {r}");
                        return TextureHandle.Null;
                    }
                    _currentImageIndex = imageIndex;
                    _getNextImage = false;
                    _ctx.Immediate!.WaitSemaphore(acquireSemaphore);
                }
            }
        }
        return _currentImageIndex < NumSwapchainImages
            ? SwapchainTextures[_currentImageIndex]
            : TextureHandle.Null;
    }

    #region IDisposable Support
    private bool _disposedValue;

    private void Dispose(bool disposing)
    {
        if (!_disposedValue)
        {
            if (disposing)
            {
                foreach (var handle in SwapchainTextures)
                {
                    if (handle.Empty)
                    {
                        continue;
                    }
                    _ctx.Destroy(handle);
                }
                unsafe
                {
                    _deviceApi.vkDestroySwapchainKHR(_swapchain, null);

                    foreach (var sem in AcquireSemaphore)
                    {
                        _deviceApi.vkDestroySemaphore(sem, null);
                    }
                    foreach (var sem in RenderCompleteSemaphore)
                    {
                        _deviceApi.vkDestroySemaphore(sem, null);
                    }
                    foreach (var fence in PresentFence)
                    {
                        if (fence.IsNotNull)
                            _deviceApi.vkDestroyFence(fence, null);
                    }
                }
            }

            // TODO: free unmanaged resources (unmanaged objects) and override finalizer
            // TODO: set large fields to null
            _disposedValue = true;
        }
    }

    // // TODO: override finalizer only if 'Dispose(bool disposing)' has code to free unmanaged resources
    // ~VulkanSwapChain()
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
}
