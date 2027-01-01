using System.Diagnostics.CodeAnalysis;
using HelixToolkit.Nex.Trace;

namespace HelixToolkit.Nex.Graphics.Vulkan;

public enum CheckpointType
{
    None = 0,
    Nvidia = 1,
}

public sealed class VulkanContextConfig()
{
    public delegate VkSurfaceKHR CreateSurface(VkInstance instance);
    public readonly VkVersion VulkanVersion = VkVersion.Version_1_3;

    /// <summary>
    /// When true, the Vulkan validation callback will invoke std::terminate() after logging any validation error. This is useful for development and debugging to immediately catch and diagnose validation issues. Default false, as it can be disruptive in production environments, but can be enabled when running with a debugger attached to break on the exception.
    /// </summary>
    public bool TerminateOnValidationError = false; // invoke std::terminate() on any validation error

    /// <summary>
    /// When true, enables Vulkan validation layers if available. This will cause the application to log detailed validation messages for any incorrect Vulkan API usage, which is extremely useful for development and debugging. Default is true if the KHRONOS validation layer is available, false otherwise.
    /// </summary>
    public bool EnableValidation = true;

    /// <summary>
    /// When true, enables debug labels for Vulkan objects and command buffers. This allows tools like RenderDoc to display human-readable names for Vulkan resources, which can greatly aid in debugging and profiling. Default true.
    /// </summary>
    public bool EnableDebugLabels = true;

    public ColorSpace SwapchainRequestedColorSpace = ColorSpace.SRGB_NONLINEAR;

    /// <summary>
    /// If set, VulkanContext will try to use this present mode for the swapchain. If the requested mode is not available,
    /// it will fall back to the best available mode (preferring FIFORelaxed > FIFO > MAILBOX > IMMEDIATE).
    /// </summary>
    public VkPresentModeKHR? PreferredPresentMode = VkPresentModeKHR.FifoRelaxed;

    /// <summary>
    /// When true, enables Vulkan Memory Allocator (VMA) for efficient memory management. Default true.
    /// </summary>
    public bool EnableVma = true;

    /// <summary>
    /// The directory for keeping compiled shaders, so that only new and changed shaders are compiled when the application starts.
    /// It is created if needed, can be shared by several applications, and is limited to about 64 MB. Use a directory that only the user can write to,
    /// for example inside <see cref="Environment.SpecialFolder.LocalApplicationData"/>. Get that folder with <see cref="Environment.SpecialFolderOption.Create"/>,
    /// since its path is empty on Linux if it does not exist. Default null, which disables the cache.
    /// </summary>
    public string? ShaderCacheDirectory = null;

    public nint PipelineCacheData = nint.Zero;
    public size_t PipelineCacheDataSize = 0;
    public readonly List<string> ExtensionsInstance = []; // add extra instance extensions on top of required ones
    public readonly List<string> ExtensionsDevice = []; // add extra device extensions on top of required ones
    public nint ExtensionsDeviceFeatures = nint.Zero; // inserted into VkPhysicalDeviceVulkan11Features::pNext
    public bool UseWayland = true; // use Wayland instead of X11 on Linux (requires VK_KHR_wayland_surface)

    // LVK knows about these extensions and can manage them automatically upon request
    public bool EnableHeadlessSurface = false; // VK_EXT_headless_surface

    /// <summary>
    /// When true, enables VK_KHR_external_memory_win32 and VK_KHR_external_memory
    /// device extensions during Vulkan device creation. When the driver supports it,
    /// VK_KHR_win32_keyed_mutex is enabled as well for D3D11 keyed-mutex synchronization.
    /// Default false.
    /// </summary>
    public bool EnableExternalMemoryWin32 = false;

    /// <summary>
    /// When true, enables VK_KHR_external_memory_fd and VK_KHR_external_semaphore_fd
    /// device extensions (and, when supported, the optional VK_EXT_external_memory_dma_buf)
    /// during Vulkan device creation. This is the Linux equivalent of
    /// <see cref="EnableExternalMemoryWin32"/> and is used by the interop layer to share
    /// images via POSIX file descriptors. Default false.
    /// </summary>
    public bool EnableExternalMemoryFd = false;

    /// <summary>
    /// Optional LUID filter. When set, VulkanContext will only select a physical device
    /// whose VkPhysicalDeviceIDProperties.deviceLUID matches this value.
    /// Used by the interop layer to ensure Vulkan and DirectX use the same GPU.
    /// </summary>
    public byte[]? RequiredDeviceLuid;

    public delegate void ShaderModuleErrorCallback(
        in string errorMessage,
        in string sourceFile,
        int lineNumber,
        int columnNumber
    );

    public CreateSurface? OnCreateSurface = null; // custom surface creator, if not set, default surface creation will be used

    /// <summary>
    /// Force to use integrated GPU if available. This is useful for testing and debugging on systems with both integrated and discrete GPUs, but should be used with caution as it may lead to suboptimal performance. Default false.
    /// </summary>
    public bool ForceIntegratedGPU = false;

    /// <summary>
    /// Maximum staging buffer size. Default is 128MB.
    /// </summary>
    public uint MaxStagingBufferSize = 128u * 1024u * 1024u;

    /// <summary>
    /// When true, enables a lazy buffer barrier strategy, where buffer memory barriers are only inserted when necessary based on dirty state tracking.
    /// This can improve performance by reducing redundant barriers, but may lead to subtle synchronization issues if not used carefully. Default true.
    /// Disable this if you encounter synchronization issues or want to ensure maximum correctness at the cost of potential performance overhead from extra barriers.
    /// </summary>
    public bool EnableLazyBufferBarrier = true;
};

internal sealed partial class VulkanContext
{
    public const uint32_t KMaxYcbcrConversionData = 256; // maximum number of Ycbcr conversions that can be created in the context
    internal const string Win32KeyedMutexExtension = "VK_KHR_win32_keyed_mutex";
    public const uint32_t KDescriptorSetInputAttachments = 1;
    private static readonly ILogger _logger = LogManager.Create<VulkanContext>();
    private static readonly ITracer _tracer = TracerFactory.GetTracer(nameof(VulkanContext));

    public override string Name { get; } = nameof(VulkanContext);

    [StructLayout(LayoutKind.Sequential)]
    private struct ValidationSettings
    {
        public bool TerminateOnValidationError;
    }

    private NativeObj<ValidationSettings>? _validationSettings;
    private readonly nint _window = nint.Zero;
    private readonly nint _display = nint.Zero;
    private readonly FastList<VkFormat> _deviceDepthFormats = [];
    private readonly FastList<VkSurfaceFormatKHR> _deviceSurfaceFormats = [];
    private VkSurfaceCapabilitiesKHR _deviceSurfaceCaps = new();
    private readonly FastList<VkPresentModeKHR> _devicePresentModes = [];
    private readonly Queue<DeferredTask> _deferredTasks = [];

    private struct YcbcrConversionData
    {
        public VkSamplerYcbcrConversionInfo Info;
        public SamplerResource Sampler;
    };

    private readonly YcbcrConversionData[] _ycbcrConversionData = new YcbcrConversionData[
        KMaxYcbcrConversionData
    ]; // indexed by lvk::Format

    private VkInstance _vkInstance = VkInstance.Null;
    private readonly VkDebugUtilsMessengerEXT _vkDebugUtilsMessenger =
        VkDebugUtilsMessengerEXT.Null;
    private VkSurfaceKHR _vkSurface = VkSurfaceKHR.Null;
    private VkPhysicalDevice _vkPhysicalDevice = VkPhysicalDevice.Null;
    private VkDevice _vkDevice = VkDevice.Null;

    private uint32_t _khronosValidationVersion = 0;
    private bool _hasExtHeadlessSurface = false; // VK_EXT_headless_surface

    private VkPhysicalDeviceVulkan13Features _vkFeatures13 = new();
    private VkPhysicalDeviceVulkan12Features _vkFeatures12 = new();
    private VkPhysicalDeviceVulkan11Features _vkFeatures11 = new();
    private VkPhysicalDeviceMeshShaderFeaturesEXT _vkFeatureMeshShader = new();
    private VkPhysicalDeviceFeatures2 _vkFeatures10 = new();

    private VkPhysicalDeviceVulkan13Properties _vkPhysicalDeviceVulkan13Properties = new();
    private VkPhysicalDeviceVulkan12Properties _vkPhysicalDeviceVulkan12Properties = new();
    private VkPhysicalDeviceVulkan11Properties _vkPhysicalDeviceVulkan11Properties = new();
    private VkPhysicalDeviceProperties2 _vkPhysicalDeviceProperties2 = new();
    private VulkanSwapchain? _swapchain = null;

    /// <summary>
    /// The requested size of a swapchain that could not be created yet, for example because the window
    /// is minimized. It is created when the next image is acquired.
    /// </summary>
    private VkExtent2D? _pendingSwapchainSize;
    private VulkanStagingDevice? _stagingDevice = null;
    private VulkanImmediateCommands? _immediate = null;

    // Dedicated immediate-command instance (its own command pool + semaphore chain) for staging
    // uploads. When no dedicated transfer queue exists, uploads target the graphics queue and are
    // frequently driven from a background import thread; giving them a separate instance keeps the
    // render loop's per-frame command pool and semaphore chain uncontended, while the shared
    // graphics VkQueue is serialized via a queue-submit lock passed to both instances. See
    // VulkanImmediateCommands.SubmitLock / _queueSubmitLock.
    private VulkanImmediateCommands? _uploadImmediate = null;

    private VulkanTransferQueue? _transferQueue = null;
    private VkDescriptorSetLayout _vkDesSetLayout = VkDescriptorSetLayout.Null;
    private VkDescriptorSetLayout _dslInputAttachments = VkDescriptorSetLayout.Null;
    private VkDescriptorPool _vkDesPool = VkDescriptorPool.Null;
    private VkDescriptorSet _vkDesSet = VkDescriptorSet.Null;
    private VkPipelineCache _pipelineCache = VkPipelineCache.Null;
    private VkDebugUtilsMessengerEXT _debugMessenger = VkDebugUtilsMessengerEXT.Null;
    private VmaAllocator _vma = VmaAllocator.Null;
    private CommandBuffer? _currentCommandBuffer;
    private readonly SubmitTimeline _submitTimeline;
    private readonly Lock _ycbcrLock = new();

    /// <summary>
    /// Immutable samplers of the YUV binding in the current descriptor set layout, one for each texture
    /// slot. Empty if there was no YUV texture.
    /// </summary>
    private VkSampler[] _yuvSamplers = [];
    private uint32_t _maxCombinedImageSamplerDescriptorCount = 1;
    private TextureResource _dummyTexture = TextureResource.Null;
    private SamplerResource _defaultSampler = SamplerResource.Null;
    private readonly List<string> _deviceExtensions =
    [
        HxVkUtils.ToName(VK.VK_KHR_SWAPCHAIN_EXTENSION_NAME),
        HxVkUtils.ToName(VK.VK_KHR_PUSH_DESCRIPTOR_EXTENSION_NAME),
        HxVkUtils.ToName(VK.VK_KHR_DYNAMIC_RENDERING_EXTENSION_NAME),
        HxVkUtils.ToName(VK.VK_EXT_EXTENDED_DYNAMIC_STATE_EXTENSION_NAME),
        HxVkUtils.ToName(VK.VK_EXT_COLOR_WRITE_ENABLE_EXTENSION_NAME),
    ];
    private readonly List<string> _instanceExtensions = [];
    private readonly HashSet<string> _supportedExtensions = [];

    public string DeviceName { get; private set; } = string.Empty;

    /// <summary>
    /// The 8-byte LUID reported by <c>VkPhysicalDeviceIDProperties</c> for the selected physical
    /// device, or <c>null</c> when the driver does not expose a valid LUID. Used by the interop
    /// layer to create its D3D11 device on the same adapter as Vulkan.
    /// </summary>
    public byte[]? PhysicalDeviceLuid { get; private set; }

    public ref readonly VkPhysicalDeviceProperties2 VkPhysicalDeviceProperties2 =>
        ref _vkPhysicalDeviceProperties2;
    public ref readonly VkPhysicalDeviceVulkan11Properties VkPhysicalDeviceVulkan11Properties =>
        ref _vkPhysicalDeviceVulkan11Properties;
    public ref readonly VkPhysicalDeviceVulkan12Properties VkPhysicalDeviceVulkan12Properties =>
        ref _vkPhysicalDeviceVulkan12Properties;

    public ref readonly VkPhysicalDeviceVulkan13Properties VkPhysicalDeviceVulkan13Properties =>
        ref _vkPhysicalDeviceVulkan13Properties;

    public bool SupportMeshShader => _vkFeatureMeshShader.meshShader;

    public CheckpointType CheckpointType { private set; get; } = CheckpointType.None;
    public IReadOnlyList<string> DeviceExtensions => _deviceExtensions;
    public IReadOnlyList<string> InstanceExtensions => _instanceExtensions;
    internal IReadOnlyList<string> InstanceLayers { get; private set; } = [];
    public IReadOnlyList<VkFormat> DeviceDepthFormats => _deviceDepthFormats.AsReadOnly();
    public IReadOnlyList<VkSurfaceFormatKHR> DeviceSurfaceFormats =>
        _deviceSurfaceFormats.AsReadOnly();
    public IReadOnlyList<VkPresentModeKHR> DevicePresentModes => _devicePresentModes.AsReadOnly();
    public VkSurfaceCapabilitiesKHR DeviceSurfaceCapabilities => _deviceSurfaceCaps;

    public DeviceQueues DeviceQueues { get; } = new();
    public VulkanSwapchain? Swapchain => _swapchain;
    public VkSemaphore TimelineSemaphore { private set; get; } = VkSemaphore.Null;
    public VulkanImmediateCommands? Immediate => _immediate;

    /// <summary>
    /// Immediate-command instance used by <see cref="StagingDevice"/> for buffer/texture uploads.
    /// Separate command pool and semaphore chain from <see cref="Immediate"/> so background uploads
    /// never contend with the render loop's per-frame recording; both share the same graphics queue
    /// (serialized internally). Falls back to <see cref="Immediate"/> if not created.
    /// </summary>
    public VulkanImmediateCommands? UploadImmediate => _uploadImmediate ?? _immediate;

    public VulkanStagingDevice? StagingDevice => _stagingDevice;

    public DeviceQueues GraphicsQueue => DeviceQueues;

    /// <summary>
    /// Guards every call that uses the shared graphics <see cref="VkQueue"/>: all submits (including
    /// those of <see cref="VulkanTransferQueue"/> when the device has no dedicated transfer queue),
    /// presents and <c>vkDeviceWaitIdle</c>. Vulkan requires external synchronization of a queue, and
    /// background import threads submit uploads while the render thread presents. Held only around
    /// the call itself, never across a fence wait.
    /// </summary>
    internal object GraphicsQueueLock { get; } = new();

    public uint32_t CurrentMaxTextures { private set; get; } = 16;
    public uint32_t CurrentMaxSamplers { private set; get; } = 16;

    public VkDescriptorSetLayout VkDesSetLayout => _vkDesSetLayout;

    /// <summary>
    /// Changes with <see cref="VkDesSetLayout"/>, whose handle can be the same as that of a destroyed
    /// layout.
    /// </summary>
    public uint64_t DescriptorSetLayoutVersion { private set; get; } = 0;
    public VkDescriptorPool VkDesPool => _vkDesPool;
    public VkDescriptorSet VkDesSet => _vkDesSet;

    // don't use staging on devices with shared host-visible memory
    public bool UseStaging { set; get; } = true;

    public VkPipelineCache PipelineCache => _pipelineCache;

    /// <summary>
    /// The compiled shaders on disk, or <c>null</c> if <see cref="VulkanContextConfig.ShaderCacheDirectory"/> is not set.
    /// </summary>
    public SpirvDiskCache? ShaderCache { get; private set; }

    // a texture/sampler was created since the last descriptor set update. Set after changing the pool, on
    // any thread.
    private bool _awaitingCreation = false;
    public bool AwaitingCreation
    {
        set => Volatile.Write(ref _awaitingCreation, value);
        get => Volatile.Read(ref _awaitingCreation);
    }

    public VulkanContextConfig Config { get; }
    public bool UseVmaAllocator => Config.EnableVma && _vma.IsNotNull;
    public bool Has8BitIndices { private set; get; } = false; // VK_KHR_index_type_uint8 or VK_EXT_index_type_uint8
    public bool HasExtCalibratedTimestamps { private set; get; } = false;
    public bool HasExtSwapchainColorspace { private set; get; } = false;
    public bool HasExtSwapchainMaintenance1 { private set; get; } = false;
    public bool HasExtHdrMetadata { private set; get; } = false;
    public bool HasExtDeviceFault { private set; get; } = false;
    public bool HasDiagnosticCheckPoints { private set; get; } = false;
    public bool HasExtDebugUtils { private set; get; } = false;
    public bool HasWin32KeyedMutex { private set; get; } = false;

    public bool HasKHRSwapchainMaintenance1 { private set; get; } = false;

    public bool HasDedicatedTransferQueue => DeviceQueues.HasDedicatedTransferQueue;

    /// <summary>
    /// The transfers that submits to the graphics queue have to wait for to see the uploaded data. They have
    /// completed already, so the wait takes no time. The value is 0 if there are none.
    /// </summary>
    internal VkSemaphoreSubmitInfo CompletedTransfers => _transferQueue?.CompletedTransfers ?? default;
    public bool SupportsDynamicLocalRead { private set; get; } = false;

    public bool SupportsMemorylessAttachments { private set; get; } = false;

    public Pool<ShaderModule, ShaderModuleState> ShaderModulesPool { get; } = new();
    public Pool<RenderPipeline, RenderPipelineState> RenderPipelinesPool { get; } = new();
    public Pool<ComputePipeline, ComputePipelineState> ComputePipelinesPool { get; } = new();
    public Pool<Sampler, SamplerState> SamplersPool { get; } = new();
    public Pool<Buffer, VulkanBuffer> BuffersPool { get; } = new();
    public Pool<Texture, VulkanImage> TexturesPool { get; } = new();
    public Pool<QueryPool, QueryPoolState> QueriesPool { get; } = new();

    public VkDevice VkDevice => _vkDevice;

    /// <summary>
    /// Instance-level functions, available once this context's instance exists.
    /// </summary>
    public VkInstanceApi InstanceApi { get; private set; } = null!;

    /// <summary>
    /// Device-level functions, available once this context's device exists. The function pointers are
    /// only valid for that device, so never use them with objects of another context.
    /// </summary>
    public VkDeviceApi DeviceApi { get; private set; } = null!;

    public VkPhysicalDevice VkPhysicalDevice => _vkPhysicalDevice;

    public VmaAllocator VmaAllocator => _vma;

    public VkSurfaceKHR VkSurface => _vkSurface;

    public VulkanContext(VulkanContextConfig config)
    {
        Config = config;
        // Created up front: ring buffers may be constructed on any thread, and must all share it.
        _submitTimeline = new SubmitTimeline(this);
        try
        {
            CreateInstance();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to create Vulkan instance.");
            throw new Exception("Failed to create Vulkan instance.", ex);
        }
    }

    public VulkanContext(VulkanContextConfig config, IntPtr window, IntPtr display)
        : this(config)
    {
        _window = window;
        _display = display;
    }

    protected override ResultCode OnInitializing()
    {
        _vkSurface =
            Config.OnCreateSurface != null
                ? Config.OnCreateSurface(_vkInstance)
                : VkSurfaceKHR.Null;
        try
        {
            if (_vkSurface == VkSurfaceKHR.Null)
            {
                if (Config.EnableHeadlessSurface)
                {
                    CreateHeadlessSurface();
                }
                else if (_window != IntPtr.Zero || _display != IntPtr.Zero)
                {
                    CreateSurface(_window, _display);
                }
            }
            return InitContext();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to initialize vulkan context.");
            return ResultCode.RuntimeError;
        }
    }

    public bool HasSwapchain => Swapchain != null && Swapchain.Valid;
    private static readonly Lazy<bool> _isSupported = new(CheckIsSupported);

    public static bool IsSupported() => _isSupported.Value;

    private static bool CheckIsSupported()
    {
        try
        {
            unsafe
            {
                VkResult result = VK.vkInitialize();
                if (result != VkResult.Success)
                    return false;

                uint propCount;
                result = VK.vkEnumerateInstanceExtensionProperties(&propCount, null);
                if (result != VkResult.Success)
                {
                    return false;
                }

                // We require Vulkan 1.1 or higher
                VkVersion version = VK.vkEnumerateInstanceVersion();
                if (version < VkVersion.Version_1_1)
                    return false;

                // TODO: Enumerate physical devices and try to create instance.

                return true;
            }
        }
        catch
        {
            return false;
        }
    }

    public ref readonly VkPhysicalDeviceProperties GetVkPhysicalDeviceProperties()
    {
        return ref _vkPhysicalDeviceProperties2.properties;
    }

    private unsafe void CreateInstance()
    {
        _vkInstance = VkInstance.Null;
        HashSet<string> availableInstanceLayers = [.. EnumerateInstanceLayers()];
        HashSet<string> availableInstanceExtensions = [.. GetInstanceExtensions()];

        _instanceExtensions.AddRange(Config.ExtensionsInstance);
        if (!availableInstanceExtensions.Contains(HxVkUtils.ToName(VK.VK_KHR_SURFACE_EXTENSION_NAME)))
        {
            throw new Exception(
                "Vulkan: Required instance extension 'VK_KHR_surface' is not supported by the Vulkan implementation."
            );
        }
        _instanceExtensions.Add(HxVkUtils.ToName(VK.VK_KHR_SURFACE_EXTENSION_NAME)); // always required
        List<string> instanceLayers = [];

        if (Config.EnableValidation)
        {
            // Determine the optimal validation layers to enable that are necessary for useful debugging
            HxVkUtils.GetOptimalValidationLayers(availableInstanceLayers, instanceLayers);
        }
        foreach (var availableExtension in availableInstanceExtensions)
        {
            if (
                Config.EnableHeadlessSurface
                && availableExtension == HxVkUtils.ToName(VK.VK_EXT_HEADLESS_SURFACE_EXTENSION_NAME)
            )
            {
                _hasExtHeadlessSurface = true;
                _instanceExtensions.Add(HxVkUtils.ToName(VK.VK_EXT_HEADLESS_SURFACE_EXTENSION_NAME));
            }
            else if (availableExtension == HxVkUtils.ToName(VK.VK_EXT_DEBUG_UTILS_EXTENSION_NAME))
            {
                HasExtDebugUtils = true;
                _instanceExtensions.Add(HxVkUtils.ToName(VK.VK_EXT_DEBUG_UTILS_EXTENSION_NAME));
            }
            else if (availableExtension == HxVkUtils.ToName(VK.VK_EXT_SWAPCHAIN_COLOR_SPACE_EXTENSION_NAME))
            {
                _instanceExtensions.Add(HxVkUtils.ToName(VK.VK_EXT_SWAPCHAIN_COLOR_SPACE_EXTENSION_NAME));
            }
            else if (availableExtension == HxVkUtils.ToName(VK.VK_EXT_SWAPCHAIN_MAINTENANCE_1_EXTENSION_NAME))
            {
                _instanceExtensions.Add(HxVkUtils.ToName(VK.VK_EXT_SWAPCHAIN_MAINTENANCE_1_EXTENSION_NAME));
                HasExtSwapchainMaintenance1 = true;
            }
        }
        if (!Config.EnableHeadlessSurface)
        {
            if (SystemInfo.IsWindowsPlatform())
            {
                if (!availableInstanceExtensions.Contains(HxVkUtils.ToName(VK.VK_KHR_WIN32_SURFACE_EXTENSION_NAME)))
                {
                    throw new Exception(
                        "Vulkan: Required instance extension 'VK_KHR_win32_surface' is not supported by the Vulkan implementation."
                    );
                }
                _instanceExtensions.Add(HxVkUtils.ToName(VK.VK_KHR_WIN32_SURFACE_EXTENSION_NAME));
            }
            else if (SystemInfo.IsLinuxPlatform())
            {
                if (Config.UseWayland)
                {
                    if (
                        !availableInstanceExtensions.Contains(
                            HxVkUtils.ToName(VK.VK_KHR_WAYLAND_SURFACE_EXTENSION_NAME)
                        )
                    )
                    {
                        throw new Exception(
                            "Vulkan: Required instance extension 'VK_KHR_wayland_surface' is not supported by the Vulkan implementation."
                        );
                    }
                    _instanceExtensions.Add(HxVkUtils.ToName(VK.VK_KHR_WAYLAND_SURFACE_EXTENSION_NAME));
                }
                else
                {
                    if (
                        !availableInstanceExtensions.Contains(HxVkUtils.ToName(VK.VK_KHR_XLIB_SURFACE_EXTENSION_NAME))
                    )
                    {
                        throw new Exception(
                            "Vulkan: Required instance extension 'VK_KHR_xlib_surface' is not supported by the Vulkan implementation."
                        );
                    }
                    _instanceExtensions.Add(HxVkUtils.ToName(VK.VK_KHR_XLIB_SURFACE_EXTENSION_NAME));
                }
            }
        }

        VkUtf8ReadOnlyString pApplicationName = "HelixToolkit-Nex/Vulkan"u8;
        VkUtf8ReadOnlyString pEngineName = "HelixToolkit-Nex-Engine"u8;
        VkApplicationInfo appInfo = new()
        {
            pNext = null,
            pApplicationName = pApplicationName,
            applicationVersion = new VkVersion(1, 0, 0),
            pEngineName = pEngineName,
            engineVersion = new VkVersion(1, 0, 0),
            apiVersion = Config.VulkanVersion,
        };
        InstanceLayers = instanceLayers;
        using VkStringArray vkLayerNames = new(instanceLayers);
        using VkStringArray vkInstanceExtensions = new(_instanceExtensions);

        VkInstanceCreateInfo instanceCreateInfo = new()
        {
            pApplicationInfo = &appInfo,
            enabledLayerCount = vkLayerNames.Length,
            ppEnabledLayerNames = vkLayerNames,
            enabledExtensionCount = vkInstanceExtensions.Length,
            ppEnabledExtensionNames = vkInstanceExtensions,
        };
        VkDebugUtilsMessengerCreateInfoEXT debugUtilsCreateInfo = new();

        if (instanceLayers.Count > 0)
        {
            _validationSettings = NativeObj<ValidationSettings>.Create(
                new ValidationSettings
                {
                    TerminateOnValidationError = Config.TerminateOnValidationError,
                }
            );
            debugUtilsCreateInfo.messageSeverity =
                VkDebugUtilsMessageSeverityFlagsEXT.Error
                | VkDebugUtilsMessageSeverityFlagsEXT.Warning;
            debugUtilsCreateInfo.messageType =
                VkDebugUtilsMessageTypeFlagsEXT.Validation
                | VkDebugUtilsMessageTypeFlagsEXT.Performance;
            debugUtilsCreateInfo.pfnUserCallback = &DebugMessengerCallback;
            debugUtilsCreateInfo.pUserData = _validationSettings; // Pass validation settings to the callback
            instanceCreateInfo.pNext = &debugUtilsCreateInfo;
        }
        VK.vkCreateInstance(instanceCreateInfo, null, out _vkInstance).CheckResult();
        InstanceApi = VK.GetApi(_vkInstance);

        if (instanceLayers.Count > 0)
        {
            InstanceApi.vkCreateDebugUtilsMessengerEXT(
                    &debugUtilsCreateInfo,
                    null,
                    out _debugMessenger
                )
                .CheckResult();
        }

        _logger.LogInformation(
            $"Created VkInstance with version: {appInfo.apiVersion.Major}.{appInfo.apiVersion.Minor}.{appInfo.apiVersion.Patch}"
        );
        if (instanceLayers.Count > 0)
        {
            foreach (var layer in instanceLayers)
            {
                _logger.LogInformation("Instance layer '{LAYER}'", layer);
            }
        }

        foreach (var extension in InstanceExtensions)
        {
            _logger.LogInformation("Instance extension '{EXT}'", extension);
        }
    }

    [UnmanagedCallersOnly]
    private static unsafe uint DebugMessengerCallback(
        VkDebugUtilsMessageSeverityFlagsEXT messageSeverity,
        VkDebugUtilsMessageTypeFlagsEXT messageTypes,
        VkDebugUtilsMessengerCallbackDataEXT* pCallbackData,
        void* userData
    )
    {
        VkUtf8String message = new VkUtf8String(pCallbackData->pMessage)!;
        LogLevel level = LogLevel.Debug;

        level =
            messageSeverity == VkDebugUtilsMessageSeverityFlagsEXT.Error ? LogLevel.Error
            : messageSeverity == VkDebugUtilsMessageSeverityFlagsEXT.Warning ? LogLevel.Warning
            : LogLevel.Information;

        if (messageTypes == VkDebugUtilsMessageTypeFlagsEXT.Validation)
        {
            _logger.Log(level, "[Vulkan Validation]: {MESSAGE}", message);
        }
        else
        {
            _logger.Log(level, "[Vulkan]: {MESSAGE}", message);
        }
        if (
            userData != null
            && ((ValidationSettings*)userData)->TerminateOnValidationError == true
            && messageSeverity == VkDebugUtilsMessageSeverityFlagsEXT.Error
        )
        {
            _logger.LogCritical("Vulkan validation error occurred, terminating application.");
            throw new Exception("Vulkan validation error occurred, terminating application.");
        }

        return VK.VK_FALSE;
    }

    // The names are copied: they point into an array that the garbage collector may move or reuse.
    private static string[] GetInstanceExtensions()
    {
        unsafe
        {
            uint count = 0;
            VkResult result = VK.vkEnumerateInstanceExtensionProperties(&count, null);
            if (result != VkResult.Success)
            {
                return [];
            }

            if (count == 0)
            {
                return [];
            }

            var props = new VkExtensionProperties[(int)count];
            VK.vkEnumerateInstanceExtensionProperties(props);

            var extensions = new string[count];
            using var pProps = props.Pin();
            for (int i = 0; i < count; i++)
            {
                extensions[i] = new VkUtf8String(
                    ((VkExtensionProperties*)pProps.Pointer)[i].extensionName
                ).ToString()!;
            }

            return extensions;
        }
    }

    private unsafe string[] EnumerateInstanceLayers()
    {
        if (!IsSupported())
        {
            return [];
        }

        uint count = 0;
        VkResult result = VK.vkEnumerateInstanceLayerProperties(&count, null);
        if (result != VkResult.Success || count == 0)
        {
            return [];
        }

        var props = new VkLayerProperties[(int)count];
        VK.vkEnumerateInstanceLayerProperties(props).CheckResult();

        var resultExt = new string[count];
        Config.EnableValidation = false;
        using var pProps = props.Pin();
        for (int i = 0; i < count; i++)
        {
            resultExt[i] = new VkUtf8String(
                ((VkLayerProperties*)pProps.Pointer)[i].layerName
            ).ToString()!;
            if (resultExt[i] == HxVkUtils.ToName(VK.VK_LAYER_KHRONOS_VALIDATION_EXTENSION_NAME))
            {
                // We found the KHRONOS validation layer, get its version
                _khronosValidationVersion = ((VkLayerProperties*)pProps.Pointer)[i].specVersion;
                Config.EnableValidation = true; // Enable validation by default if the KHRONOS validation layer is available
            }
        }

        return resultExt;
    }

    private void CreateSurface(IntPtr window, IntPtr display)
    {
        unsafe
        {
            // Implementation for creating a Vulkan surface using the provided window and display handles.
            if (OperatingSystem.IsWindows())
            {
                VkWin32SurfaceCreateInfoKHR ci = new()
                {
                    hinstance = Native.GetModuleHandle(null),
                    hwnd = (nint)window,
                };
                VkSurfaceKHR surface;
                InstanceApi.vkCreateWin32SurfaceKHR(&ci, null, &surface).CheckResult();
                _vkSurface = surface;
            }
            else if (OperatingSystem.IsLinux())
            {
                VkSurfaceKHR surface;
                if (Config.UseWayland)
                {
                    VkWaylandSurfaceCreateInfoKHR ci = new()
                    {
                        flags = 0,
                        display = display,
                        surface = window,
                    };
                    InstanceApi.vkCreateWaylandSurfaceKHR(&ci, null, &surface).CheckResult();
                }
                else
                {
                    VkXlibSurfaceCreateInfoKHR ci = new() { dpy = display, window = (ulong)window };

                    InstanceApi.vkCreateXlibSurfaceKHR(&ci, null, &surface).CheckResult();
                }
                _vkSurface = surface;
            }
            else
            {
                throw new PlatformNotSupportedException(
                    "Unsupported platform for Vulkan surface creation."
                );
            }
        }
    }

    private void CreateHeadlessSurface()
    {
        if (!_hasExtHeadlessSurface)
        {
            return;
        }

        VkHeadlessSurfaceCreateInfoEXT ci = new() { pNext = null, flags = 0 };
        unsafe
        {
            VkSurfaceKHR surface;
            InstanceApi.vkCreateHeadlessSurfaceEXT(&ci, null, &surface).CheckResult();
            _vkSurface = surface;
        }
    }

    /// <summary>
    /// Compares two 8-byte LUID values for exact byte equality.
    /// </summary>
    /// <param name="a">First LUID (must be at least 8 bytes).</param>
    /// <param name="b">Second LUID (must be at least 8 bytes).</param>
    /// <returns>True if all 8 bytes match.</returns>
    internal static bool LuidMatches(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        if (a.Length < 8 || b.Length < 8)
            return false;

        return a[..8].SequenceEqual(b[..8]);
    }

    private bool IsDeviceSuitable(VkPhysicalDevice physicalDevice, VkSurfaceKHR surface)
    {
        var (graphicsFamily, presentFamily, computeFamily) = FindQueueFamilies(
            physicalDevice,
            surface
        );
        if (
            graphicsFamily == VK.VK_QUEUE_FAMILY_IGNORED
            || computeFamily == VK.VK_QUEUE_FAMILY_IGNORED
        )
            return false;

        if (surface == VkSurfaceKHR.Null)
        {
            return true;
        }
        if (presentFamily == VK.VK_QUEUE_FAMILY_IGNORED)
            return false;
        try
        {
            var swapChainSupport = HxVkUtils.QuerySwapChainSupport(
                InstanceApi,
                physicalDevice,
                surface
            );
            return !swapChainSupport.Formats.IsEmpty && !swapChainSupport.PresentModes.IsEmpty;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private (uint graphicsFamily, uint presentFamily, uint computeFamily) FindQueueFamilies(
        in VkPhysicalDevice device,
        in VkSurfaceKHR surface
    )
    {
        InstanceApi.vkGetPhysicalDeviceQueueFamilyProperties(device, out uint queueFamilyCount);
        var queueFamilies = new VkQueueFamilyProperties[queueFamilyCount];
        InstanceApi.vkGetPhysicalDeviceQueueFamilyProperties(device, queueFamilies);

        uint graphicsFamily = VK.VK_QUEUE_FAMILY_IGNORED;
        uint presentFamily = VK.VK_QUEUE_FAMILY_IGNORED;
        uint computeFamily = VK.VK_QUEUE_FAMILY_IGNORED; // Optional, if compute queue is needed
        uint i = 0;
        foreach (VkQueueFamilyProperties queueFamily in queueFamilies)
        {
            if (queueFamily.queueFlags.HasAllFlags(VkQueueFlags.Graphics))
            {
                graphicsFamily = i;
            }
            if (queueFamily.queueFlags.HasAllFlags(VkQueueFlags.Compute))
            {
                computeFamily = i;
            }
            if (surface != VkSurfaceKHR.Null)
            {
                // Check if this queue family supports presentation to the surface
                InstanceApi.vkGetPhysicalDeviceSurfaceSupportKHR(
                        device,
                        i,
                        surface,
                        out VkBool32 presentSupport
                    )
                    .CheckResult();
                if (presentSupport)
                {
                    presentFamily = i;
                }
            }
            if (
                graphicsFamily != VK.VK_QUEUE_FAMILY_IGNORED
                && (surface == VkSurfaceKHR.Null || presentFamily != VK.VK_QUEUE_FAMILY_IGNORED)
                && computeFamily != VK.VK_QUEUE_FAMILY_IGNORED
            )
            {
                break;
            }

            i++;
        }

        return (graphicsFamily, presentFamily, computeFamily);
    }

    private unsafe ResultCode InitContext()
    {
        using var t = _tracer.BeginScope(nameof(InitContext), nameof(VulkanContext));
        InitPhysicalDevice().CheckResult();

        InitDevice().CheckResult();

        ProbeMemorylessAttachmentSupport();

        InitImmediateCommands();

        InitPipelineCache();

        ShaderCache = SpirvDiskCache.Open(
            Config.ShaderCacheDirectory,
            GetVkPhysicalDeviceProperties()
        );

        InitVma();

        _stagingDevice = new VulkanStagingDevice(this);

        if (DeviceQueues.HasDedicatedTransferQueue)
        {
            // Create async transfer queue for background uploads
            _transferQueue = new VulkanTransferQueue(this);
        }

        InitDefaultTextureSampler();

        InitDescriptorSets();
        return ResultCode.Ok;
    }

    internal int DeferredTaskCount
    {
        get
        {
            lock (_deferredTasks)
            {
                return _deferredTasks.Count;
            }
        }
    }

    public void WaitDeferredTasks()
    {
        while (TryPeekDeferredTask(out var task))
        {
            Immediate!.Wait(task.Handle);
            if (!task.UploadHandle.Empty)
            {
                _uploadImmediate?.Wait(task.UploadHandle, reset: false);
            }
            if (TryTakeDeferredTask(task))
            {
                task.Action();
            }
        }
    }

    public void ProcessDeferredTasks()
    {
        while (
            TryPeekDeferredTask(out var task)
            && Immediate!.IsReady(task.Handle, true)
            && (_uploadImmediate?.IsReadyWithoutBlocking(task.UploadHandle) ?? true)
        )
        {
            if (TryTakeDeferredTask(task))
            {
                task.Action();
            }
        }
    }

    // The queue is never locked while waiting for the GPU or running an action: a thread that records
    // commands holds the submit lock and queues tasks.
    private bool TryPeekDeferredTask(out DeferredTask task)
    {
        lock (_deferredTasks)
        {
            return _deferredTasks.TryPeek(out task);
        }
    }

    /// <summary>
    /// Removes the task from the front of the queue before its action runs, so that no action runs twice
    /// when a wait or an action throws, or when several threads process the queue.
    /// </summary>
    /// <returns><see langword="false"/> when another thread took or retargeted the task.</returns>
    private bool TryTakeDeferredTask(in DeferredTask task)
    {
        lock (_deferredTasks)
        {
            if (
                !_deferredTasks.TryPeek(out var front)
                || !ReferenceEquals(front.Action, task.Action)
                || front.Handle.Handle != task.Handle.Handle
            )
            {
                return false;
            }
            _deferredTasks.Dequeue();
            return true;
        }
    }

    /// <summary>
    /// Moves the tasks waiting for a submit that will not happen to another submit.
    /// </summary>
    internal void RetargetDeferredTasks(SubmitHandle from, SubmitHandle to)
    {
        lock (_deferredTasks)
        {
            for (var i = _deferredTasks.Count; i > 0; --i)
            {
                var task = _deferredTasks.Dequeue();
                _deferredTasks.Enqueue(
                    task.Handle.Handle == from.Handle
                        ? new DeferredTask(task.Action, to, task.UploadHandle)
                        : task
                );
            }
        }
    }

    public void GenerateMipmap(in TextureHandle handle)
    {
        GenerateMipmap(handle, out var _);
    }

    private VkSampleCountFlags GetFramebufferMSAABitMaskVK()
    {
        ref readonly VkPhysicalDeviceLimits limits = ref GetVkPhysicalDeviceProperties().limits;
        return limits.framebufferColorSampleCounts & limits.framebufferDepthSampleCounts;
    }

    private ResultCode CreateSampler(
        in VkSamplerCreateInfo info,
        Format yuvFormat,
        out SamplerHandle sampler,
        string? debugName
    )
    {
        VkSamplerCreateInfo cinfo = info;
        unsafe
        {
            VkSamplerYcbcrConversionInfo ycbcrInfo = default;
            if (yuvFormat != Format.Invalid)
            {
                var ycbrInfo = GetOrCreateYcbcrConversionInfo(yuvFormat);
                if (!ycbrInfo.HasValue)
                {
                    throw new InvalidOperationException(
                        $"Failed to create YCbCr conversion info for format {yuvFormat}."
                    );
                }

                ycbcrInfo = ycbrInfo.Value;
                cinfo.pNext = &ycbcrInfo;
                // must be CLAMP_TO_EDGE
                // https://vulkan.lunarg.com/doc/view/1.3.268.0/windows/1.3-extensions/vkspec.html#VUID-VkSamplerCreateInfo-addressModeU-01646
                cinfo.addressModeU = VK.VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE;
                cinfo.addressModeV = VK.VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE;
                cinfo.addressModeW = VK.VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE;
                cinfo.anisotropyEnable = VK_BOOL.False;
                cinfo.unnormalizedCoordinates = VK_BOOL.False;
            }

            DeviceApi.vkCreateSampler(&cinfo, null, out var vkSampler).CheckResult();
            if (GraphicsSettings.EnableDebug && !string.IsNullOrEmpty(debugName))
            {
                this.SetDebugObjectName(
                    VK.VK_OBJECT_TYPE_SAMPLER,
                    (nuint)vkSampler.Handle,
                    $"[Vk.Sampler]: {debugName}"
                );
            }

            sampler = SamplersPool.Create(new(this, vkSampler));

            AwaitingCreation = true;
        }
        return ResultCode.Ok;
    }

    private static bool IsYuvImage([NotNullWhen(true)] VulkanImage? image) =>
        image is not null
        && image.IsSampledImage
        // multisampled images cannot be directly accessed from shaders
        && image.SampleCount.HasAllFlags(VK.VK_SAMPLE_COUNT_1_BIT)
        && image.ImageFormat.GetNumImagePlanes() > 1;

    /// <summary>
    /// Whether the current descriptor set layout has the samplers that the YUV textures need.
    /// </summary>
    private bool HasYuvSamplers(VulkanImage?[] textures)
    {
        for (var i = 0; i < textures.Length; ++i)
        {
            var image = textures[i];
            if (
                IsYuvImage(image)
                && (
                    i >= _yuvSamplers.Length
                    || _yuvSamplers[i] != GetOrCreateYcbcrSampler(image.ImageFormat.ToFormat())
                )
            )
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// Gets the samplers for all texture slots, so that the layout still fits when other textures are
    /// created.
    /// </summary>
    private VkSampler[] CreateYuvSamplers(VulkanImage?[] textures, uint32_t maxTextures)
    {
        VkSampler[] samplers = [];
        for (var i = 0; i < textures.Length; ++i)
        {
            var image = textures[i];
            if (!IsYuvImage(image))
            {
                continue;
            }
            var sampler = GetOrCreateYcbcrSampler(image.ImageFormat.ToFormat());
            if (samplers.Length == 0)
            {
                samplers = new VkSampler[maxTextures];
                // Immutable samplers must be valid, even those of unused slots
                Array.Fill(samplers, sampler);
            }
            samplers[i] = sampler;
        }
        return samplers;
    }

    private ResultCode GrowDescriptorPool(
        uint32_t maxTextures,
        uint32_t maxSamplers,
        VulkanImage?[] textures
    )
    {
        if (
            maxTextures
            > _vkPhysicalDeviceVulkan12Properties.maxDescriptorSetUpdateAfterBindSampledImages
        )
        {
            HxDebug.Assert(false);
            _logger.LogWarning(
                "Max Textures exceeded: {CURRENT} (max {MAX})",
                maxTextures,
                _vkPhysicalDeviceVulkan12Properties.maxDescriptorSetUpdateAfterBindSampledImages
            );
        }

        if (
            maxSamplers
            > _vkPhysicalDeviceVulkan12Properties.maxDescriptorSetUpdateAfterBindSamplers
        )
        {
            HxDebug.Assert(false);
            _logger.LogWarning(
                "Max Samplers exceeded: {CURRENT} (max {MAX})",
                maxSamplers,
                _vkPhysicalDeviceVulkan12Properties.maxDescriptorSetUpdateAfterBindSamplers
            );
        }

        if (VkDesSetLayout.IsNotNull)
        {
            var layout = VkDesSetLayout;
            _vkDesSetLayout = VkDescriptorSetLayout.Null;
            DeferredTask(() =>
            {
                unsafe
                {
                    DeviceApi.vkDestroyDescriptorSetLayout(layout, null);
                }
            });
        }
        if (VkDesPool.IsNotNull)
        {
            var pool = VkDesPool;
            _vkDesPool = VkDescriptorPool.Null;
            DeferredTask(() =>
            {
                unsafe
                {
                    DeviceApi.vkDestroyDescriptorPool(pool, null);
                }
            });
        }

        var yuvSamplers = CreateYuvSamplers(textures, maxTextures);
        unsafe
        {
            {
                VkShaderStageFlags stageFlags =
                    VK.VK_SHADER_STAGE_VERTEX_BIT
                    | VK.VK_SHADER_STAGE_TESSELLATION_CONTROL_BIT
                    | VK.VK_SHADER_STAGE_TESSELLATION_EVALUATION_BIT
                    | VK.VK_SHADER_STAGE_FRAGMENT_BIT
                    | VK.VK_SHADER_STAGE_COMPUTE_BIT;
                using var pImmutableSamplers = yuvSamplers.Pin();

                var bindings =
                    stackalloc VkDescriptorSetLayoutBinding[(int)Bindings.NumBindings] {
                        HxVkUtils.GetDSLBinding(
                            (uint)Bindings.Textures,
                            VK.VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE,
                            maxTextures,
                            stageFlags
                        ),
                        HxVkUtils.GetDSLBinding(
                            (uint)Bindings.Samplers,
                            VK.VK_DESCRIPTOR_TYPE_SAMPLER,
                            maxSamplers,
                            stageFlags
                        ),
                        HxVkUtils.GetDSLBinding(
                            (uint)Bindings.StorageImages,
                            VK.VK_DESCRIPTOR_TYPE_STORAGE_IMAGE,
                            maxTextures,
                            stageFlags
                        ),
                        HxVkUtils.GetDSLBinding(
                            (uint)Bindings.YUVImages,
                            VK.VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER,
                            (uint32_t)yuvSamplers.Length,
                            stageFlags,
                            (VkSampler*)pImmutableSamplers.Pointer
                        ),
                    };

                VkDescriptorBindingFlags flags =
                    VK.VK_DESCRIPTOR_BINDING_UPDATE_AFTER_BIND_BIT
                    | VK.VK_DESCRIPTOR_BINDING_UPDATE_UNUSED_WHILE_PENDING_BIT
                    | VK.VK_DESCRIPTOR_BINDING_PARTIALLY_BOUND_BIT;
                var bindingFlags = new VkDescriptorBindingFlags[(int)Bindings.NumBindings];

                for (int i = 0; i < (int)Bindings.NumBindings; ++i)
                {
                    bindingFlags[i] = flags;
                }
                using var pBindingFlags = bindingFlags.Pin();
                VkDescriptorSetLayoutBindingFlagsCreateInfo setLayoutBindingFlagsCI = new()
                {
                    bindingCount = (uint32_t)Bindings.NumBindings,
                    pBindingFlags = (VkDescriptorBindingFlags*)pBindingFlags.Pointer,
                };

                VkDescriptorSetLayoutCreateInfo dslci = new()
                {
                    pNext = &setLayoutBindingFlagsCI,
                    flags = VkDescriptorSetLayoutCreateFlags.UpdateAfterBindPool,
                    bindingCount = (uint32_t)Bindings.NumBindings,
                    pBindings = bindings,
                };

                DeviceApi.vkCreateDescriptorSetLayout(&dslci, null, out _vkDesSetLayout)
                    .CheckResult();
                ++DescriptorSetLayoutVersion;

                if (GraphicsSettings.EnableDebug)
                {
                    // Set debug name for the descriptor set layout
                    this.SetDebugObjectName(
                        VkObjectType.DescriptorSetLayout,
                        (nuint)VkDesSetLayout,
                        "[Vk.DescSetLayout]: VulkanContext::vkDSL_"
                    );
                }
            }

            {
                // create default descriptor pool and allocate 1 descriptor set
                var poolSizes =
                    stackalloc VkDescriptorPoolSize[(int)Bindings.NumBindings] {
                        new VkDescriptorPoolSize
                        {
                            type = VK.VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE,
                            descriptorCount = maxTextures,
                        },
                        new VkDescriptorPoolSize
                        {
                            type = VK.VK_DESCRIPTOR_TYPE_SAMPLER,
                            descriptorCount = maxSamplers,
                        },
                        new VkDescriptorPoolSize
                        {
                            type = VK.VK_DESCRIPTOR_TYPE_STORAGE_IMAGE,
                            descriptorCount = maxTextures,
                        },
                        new VkDescriptorPoolSize
                        {
                            type = VK.VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER,
                            descriptorCount = maxTextures,
                        },
                    };
                uint numPoolSizes = 3;
                if (yuvSamplers.Length > 0)
                {
                    poolSizes[numPoolSizes++] = new VkDescriptorPoolSize
                    {
                        type = VK.VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER,
                        descriptorCount = _maxCombinedImageSamplerDescriptorCount * maxTextures,
                    };
                }
                VkDescriptorPoolCreateInfo ci = new()
                {
                    flags = VkDescriptorPoolCreateFlags.UpdateAfterBind,
                    maxSets = 1,
                    poolSizeCount = numPoolSizes,
                    pPoolSizes = poolSizes,
                };
                DeviceApi.vkCreateDescriptorPool(&ci, null, out _vkDesPool).CheckResult();

                var vkDSL = VkDesSetLayout;
                VkDescriptorSetAllocateInfo ai = new()
                {
                    descriptorPool = VkDesPool,
                    descriptorSetCount = 1,
                    pSetLayouts = &vkDSL,
                };
                var vkDSet = VkDescriptorSet.Null;
                DeviceApi.vkAllocateDescriptorSets(&ai, &vkDSet).CheckResult();
                _vkDesSet = vkDSet;
            }
        }
        // Not before everything is created: otherwise the next update would not try again
        CurrentMaxTextures = maxTextures;
        CurrentMaxSamplers = maxSamplers;
        _yuvSamplers = yuvSamplers;
        return ResultCode.Ok;
    }

    private VkSampler GetOrCreateYcbcrSampler(Format format)
    {
        lock (_ycbcrLock)
        {
            var info = GetOrCreateYcbcrConversionInfo(format);

            return info is null
                ? VkSampler.Null
                : SamplersPool.Get(_ycbcrConversionData[(int)format].Sampler.Handle);
        }
    }

    internal VkSamplerYcbcrConversionInfo? GetOrCreateYcbcrConversionInfo(Format format)
    {
        // Textures can be created on any thread. Reentrant, as creating the sampler needs the conversion.
        lock (_ycbcrLock)
        {
            return GetOrCreateYcbcrConversionInfoLocked(format);
        }
    }

    private VkSamplerYcbcrConversionInfo? GetOrCreateYcbcrConversionInfoLocked(Format format)
    {
        if (_ycbcrConversionData[(int)format].Info.sType != 0)
        {
            return _ycbcrConversionData[(int)format].Info;
        }
        if (!_vkFeatures11.samplerYcbcrConversion)
        {
            _logger.LogError("Ycbcr samplers are not supported.");
            return null;
        }
        var vkFormat = format.ToVk();
        VkFormatProperties2 props = new();
        unsafe
        {
            InstanceApi.vkGetPhysicalDeviceFormatProperties2(_vkPhysicalDevice, vkFormat, &props);
        }
        bool cosited =
            (props.formatProperties.optimalTilingFeatures & VK.VK_FORMAT_FEATURE_COSITED_CHROMA_SAMPLES_BIT) != 0;
        bool midpoint =
            (props.formatProperties.optimalTilingFeatures & VK.VK_FORMAT_FEATURE_MIDPOINT_CHROMA_SAMPLES_BIT) != 0;
        bool isDisjoint = (props.formatProperties.optimalTilingFeatures & VK.VK_FORMAT_FEATURE_DISJOINT_BIT) != 0;
        if (!cosited && !midpoint)
        {
            _logger.LogError("Ycbcr samplers are not supported for {FORMAT}.", format);
            return null;
        }
        VkSamplerYcbcrConversionCreateInfo ci = new()
        {
            format = vkFormat,
            ycbcrModel = VK.VK_SAMPLER_YCBCR_MODEL_CONVERSION_YCBCR_709,
            ycbcrRange = VK.VK_SAMPLER_YCBCR_RANGE_ITU_NARROW,
            components = new VkComponentMapping(
                VK.VK_COMPONENT_SWIZZLE_IDENTITY,
                VK.VK_COMPONENT_SWIZZLE_IDENTITY,
                VK.VK_COMPONENT_SWIZZLE_IDENTITY,
                VK.VK_COMPONENT_SWIZZLE_IDENTITY
            ),
            xChromaOffset = midpoint
                ? VK.VK_CHROMA_LOCATION_MIDPOINT
                : VK.VK_CHROMA_LOCATION_COSITED_EVEN,
            yChromaOffset = midpoint
                ? VK.VK_CHROMA_LOCATION_MIDPOINT
                : VK.VK_CHROMA_LOCATION_COSITED_EVEN,
            chromaFilter = VK.VK_FILTER_LINEAR,
            forceExplicitReconstruction = VK_BOOL.False,
        };
        VkSamplerYcbcrConversionInfo info = new();
        unsafe
        {
            DeviceApi.vkCreateSamplerYcbcrConversion(&ci, null, &info.conversion)
                .CheckResult("Failed on vkCreateSamplerYcbcrConversion.");
            VkSamplerYcbcrConversionImageFormatProperties samplerYcbcrConversionImageFormatProps =
                new();
            VkImageFormatProperties2 imageFormatProps = new()
            {
                pNext = &samplerYcbcrConversionImageFormatProps,
            };
            VkPhysicalDeviceImageFormatInfo2 imageFormatInfo = new()
            {
                format = vkFormat,
                type = VK.VK_IMAGE_TYPE_2D,
                tiling = VK.VK_IMAGE_TILING_OPTIMAL,
                usage = VK.VK_IMAGE_USAGE_SAMPLED_BIT,
                flags = isDisjoint ? VK.VK_IMAGE_CREATE_DISJOINT_BIT : VkImageCreateFlags.None,
            };
            InstanceApi.vkGetPhysicalDeviceImageFormatProperties2(
                    VkPhysicalDevice,
                    &imageFormatInfo,
                    &imageFormatProps
                )
                .CheckResult("Failed on vkGetPhysicalDeviceImageFormatProperties2");
            HxDebug.Assert(
                samplerYcbcrConversionImageFormatProps.combinedImageSamplerDescriptorCount <= 3
            );
            _maxCombinedImageSamplerDescriptorCount = Math.Max(
                _maxCombinedImageSamplerDescriptorCount,
                samplerYcbcrConversionImageFormatProps.combinedImageSamplerDescriptorCount
            );
        }

        var cinfo = HxVkExtensions.ToVkSamplerCreateInfo(
            new SamplerStateDesc(),
            GetVkPhysicalDeviceProperties().limits
        );

        _ycbcrConversionData[(int)format].Info = info;
        var ret = CreateSampler(cinfo, format, out var sampler, "YUV sampler");
        if (ret != ResultCode.Ok)
        {
            HxDebug.Assert(false, "Failed to create YUV sampler.");
            return null;
        }
        _ycbcrConversionData[(int)format].Sampler = new SamplerResource(this, sampler);

        return _ycbcrConversionData[(int)format].Info;
    }

    public void DeferredTask(Action action)
    {
        DeferredTask(action, SubmitHandle.Null);
    }

    public void DeferredTask(Action action, SubmitHandle handle)
    {
        HxDebug.Assert(Immediate is not null);
        lock (_deferredTasks)
        {
            // Read inside the lock, so that Discard finds every task queued for the discarded submit
            if (handle.Empty)
            {
                handle = Immediate!.GetNextSubmitHandle();
            }
            _deferredTasks.Enqueue(new DeferredTask(action, handle, LastUploadHandle));
        }
    }

    private SubmitHandle LastUploadHandle =>
        _uploadImmediate?.GetLastSubmitHandle() ?? SubmitHandle.Null;

    /// <summary>
    /// Runs the action now if all submits have completed, or else once they have.
    /// </summary>
    internal void RunWhenUnused(Action action)
    {
        if (Immediate is null)
        {
            return; // The context is disposed, and its device with everything created from it is gone
        }
        if (
            Immediate.IsReady(Immediate.GetNextSubmitHandle())
            && (_uploadImmediate?.IsReadyWithoutBlocking(LastUploadHandle) ?? true)
        )
        {
            action();
        }
        else
        {
            DeferredTask(action);
        }
    }

    /// <summary>
    /// Waits until no queue has work left. <c>vkDeviceWaitIdle</c> has no timeout and must not run while
    /// another thread submits, so all submits are waited for with a timeout and new ones are held off.
    /// </summary>
    /// <exception cref="GpuWaitTimeoutException">The GPU did not finish in time.</exception>
    /// <exception cref="VkException">The device was lost.</exception>
    internal void WaitDeviceIdle()
    {
        lock (_immediate!.SubmitLock)
        {
            _immediate.WaitAll(reset: false);
            // Always the second lock: uploads run while a frame is recorded, never the other way round
            lock (UploadImmediate!.SubmitLock)
            {
                UploadImmediate.WaitAll(reset: false);
                if (_transferQueue is null)
                {
                    WaitQueues();
                }
                else
                {
                    _transferQueue.RunWhileIdle(WaitQueues);
                }
            }
        }

        void WaitQueues()
        {
            lock (GraphicsQueueLock)
            {
                DeviceApi.vkDeviceWaitIdle().CheckResult();
            }
        }
    }

    public ResultCode InitSwapchain(uint32_t width, uint32_t height)
    {
        if (_vkDevice.IsNull || Immediate is null)
        {
            _logger.LogWarning("Call initContext() first");
            return ResultCode.RuntimeError;
        }
        using var t = _tracer.BeginScope(nameof(InitSwapchain), nameof(VulkanContext));
        // Stays set if this returns early or throws
        _pendingSwapchainSize = width == 0 || height == 0 ? null : new VkExtent2D(width, height);
        unsafe
        {
            if (Swapchain is not null && Swapchain.Valid)
            {
                if (
                    _pendingSwapchainSize is not null
                    && GetSurfaceExtent() is { width: 0 } or { height: 0 }
                )
                {
                    return ResultCode.Ok; // Minimized in the meantime
                }
                WaitDeviceIdle();
                Disposer.DisposeAndRemove(ref _swapchain);
                // A discarded frame leaves the semaphore of its acquired image configured
                Immediate.ClearSemaphores();
                DeviceApi.vkDestroySemaphore(TimelineSemaphore, null);
                TimelineSemaphore = VkSemaphore.Null;
            }

            if (width == 0 || height == 0)
            {
                return ResultCode.Ok;
            }

            _swapchain = new(this, width, height);
            if (!_swapchain.Valid)
            {
                Disposer.DisposeAndRemove(ref _swapchain);
                return ResultCode.Ok; // Minimized in the meantime
            }

            TimelineSemaphore = this.CreateSemaphoreTimeline(
                _swapchain.NumSwapchainImages - 1,
                "Semaphore: timelineSemaphore"
            );
            _pendingSwapchainSize = null;

            return ResultCode.Ok;
        }
    }

    /// <summary>
    /// Recreates the swapchain with the current size of the surface if it is out of date, or if an
    /// earlier attempt could not create it. The application may not get a resize event for this, for
    /// example when a window is restored to its old size.
    /// </summary>
    /// <returns>
    /// Whether there is a new swapchain. There is none while the surface has no area, which is the case
    /// for a minimized window.
    /// </returns>
    private bool RecreateSwapchainIfNeeded()
    {
        var needed = _pendingSwapchainSize is not null || (HasSwapchain && Swapchain!.OutOfDate);
        if (!needed || (HasSwapchain && Swapchain!.HasAcquiredImage))
        {
            return false;
        }
        var extent = GetSurfaceExtent();
        var width = extent.width;
        var height = extent.height;
        if (width == 0 || height == 0)
        {
            return false;
        }
        if (width == uint.MaxValue)
        {
            // The surface takes the size of the swapchain (Wayland)
            width = _pendingSwapchainSize?.width ?? Swapchain!.Width;
            height = _pendingSwapchainSize?.height ?? Swapchain!.Height;
        }
        return InitSwapchain(width, height) == ResultCode.Ok && HasSwapchain;
    }

    private unsafe VkExtent2D GetSurfaceExtent()
    {
        VkSurfaceCapabilitiesKHR caps = new();
        InstanceApi
            .vkGetPhysicalDeviceSurfaceCapabilitiesKHR(_vkPhysicalDevice, _vkSurface, &caps)
            .CheckResult();
        return caps.currentExtent;
    }

    private unsafe void QuerySurfaceCapabilities()
    {
        // enumerate only the formats we are using
        VkFormat[] depthFormats =
        [
            VkFormat.D32SfloatS8Uint,
            VkFormat.D24UnormS8Uint,
            VkFormat.D16UnormS8Uint,
            VkFormat.D32Sfloat,
            VkFormat.D16Unorm,
        ];
        foreach (var depthFormat in depthFormats)
        {
            VkFormatProperties formatProps;
            InstanceApi.vkGetPhysicalDeviceFormatProperties(_vkPhysicalDevice, depthFormat, &formatProps);

            if (formatProps.optimalTilingFeatures != VkFormatFeatureFlags.None)
            {
                _deviceDepthFormats.Add(depthFormat);
            }
        }

        if (_vkSurface.IsNull)
        {
            return;
        }

        {
            VkSurfaceCapabilitiesKHR capabilities = new();
            InstanceApi.vkGetPhysicalDeviceSurfaceCapabilitiesKHR(
                    _vkPhysicalDevice,
                    _vkSurface,
                    &capabilities
                )
                .CheckResult();
            _deviceSurfaceCaps = capabilities;
        }

        uint32_t formatCount;
        InstanceApi.vkGetPhysicalDeviceSurfaceFormatsKHR(_vkPhysicalDevice, _vkSurface, &formatCount, null);

        if (formatCount > 0)
        {
            _deviceSurfaceFormats.Resize((int)formatCount);
            using var pSurfaceFormats = _deviceSurfaceFormats.GetInternalArray().Pin();

            // Get the surface formats supported by the physical device
            InstanceApi.vkGetPhysicalDeviceSurfaceFormatsKHR(
                    _vkPhysicalDevice,
                    _vkSurface,
                    &formatCount,
                    (VkSurfaceFormatKHR*)pSurfaceFormats.Pointer
                )
                .CheckResult();
        }

        uint32_t presentModeCount;
        InstanceApi.vkGetPhysicalDeviceSurfacePresentModesKHR(
            _vkPhysicalDevice,
            _vkSurface,
            &presentModeCount,
            null
        );

        if (presentModeCount > 0)
        {
            _devicePresentModes.Resize((int)presentModeCount);
            using var pPresentModes = _devicePresentModes.GetInternalArray().Pin();
            // Get the present modes supported by the physical device
            InstanceApi.vkGetPhysicalDeviceSurfacePresentModesKHR(
                    _vkPhysicalDevice,
                    _vkSurface,
                    &presentModeCount,
                    (VkPresentModeKHR*)pPresentModes.Pointer
                )
                .CheckResult();
        }
    }

    /// <summary>
    /// Creating larger host visible buffers fails. Lets tests simulate a lack of memory.
    /// </summary>
    internal ulong HostVisibleBufferLimit { get; set; } = ulong.MaxValue;

    public ResultCode CreateBuffer(
        in VkDeviceSize bufferSize,
        VkBufferUsageFlags usageFlags,
        VkMemoryPropertyFlags memFlags,
        out BufferHandle buffer,
        string? debugName
    )
    {
        buffer = BufferHandle.Null;
        HxDebug.Assert(bufferSize > 0);
        ref readonly var limits = ref GetVkPhysicalDeviceProperties().limits;
        if (usageFlags.HasAllFlags(VK.VK_BUFFER_USAGE_UNIFORM_BUFFER_BIT))
        {
            if (bufferSize > limits.maxUniformBufferRange)
            {
                _logger.LogError(
                    "Buffer size {SIZE} exceeds max uniform buffer range {MAX}",
                    bufferSize,
                    limits.maxUniformBufferRange
                );
                buffer = BufferHandle.Null;
                return ResultCode.ArgumentOutOfRange;
            }
        }

        if (bufferSize > limits.maxStorageBufferRange)
        {
            _logger.LogError(
                "Buffer size {SIZE} exceeds max storage buffer range {MAX}",
                bufferSize,
                limits.maxStorageBufferRange
            );
            buffer = BufferHandle.Null;
            return ResultCode.ArgumentOutOfRange;
        }

        if (
            bufferSize > HostVisibleBufferLimit
            && memFlags.HasAllFlags(VK.VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT)
        )
        {
            return ResultCode.OutOfMemory;
        }

        VulkanBuffer buf = new(this, bufferSize, usageFlags, memFlags);

        var ret = buf.Create(debugName);
        if (ret.HasError())
        {
            _logger.LogError("Failed to create buffer: {ERROR}", ret.ToString());
            buf.Dispose();
            return ret;
        }

        buffer = BuffersPool.Create(buf);
        return ResultCode.Ok;
    }

    public void BindDefaultDescriptorSets(
        in VkCommandBuffer cmdBuf,
        VkPipelineBindPoint bindPoint,
        in VkPipelineLayout layout
    )
    {
        unsafe
        {
            const int length = (int)(KDescriptorSetInputAttachments + 1);
            VkDescriptorSet* dsets = stackalloc VkDescriptorSet[length];
            for (int i = 0; i < length; ++i)
            {
                dsets[i] = VkDesSet;
            }
            DeviceApi.vkCmdBindDescriptorSets(cmdBuf, bindPoint, layout, 0, 1, &dsets[0], 0, null);
        }
    }

    public void CheckAndUpdateDescriptorSets()
    {
        if (!AwaitingCreation)
        {
            // nothing to update here
            return;
        }

        // Cleared before looking at the pools: what other threads create from now on needs another update
        Interlocked.Exchange(ref _awaitingCreation, false);
        var updated = false;
        try
        {
            updated = UpdateDescriptorSets();
        }
        finally
        {
            if (!updated)
            {
                AwaitingCreation = true;
            }
        }
    }

    private bool UpdateDescriptorSets()
    {
        HxDebug.Assert(TexturesPool.Count >= 1);
        HxDebug.Assert(SamplersPool.Count >= 1);

        // Other threads may create more at any time
        var textures = TexturesPool.GetSnapshot();
        var samplers = SamplersPool.GetSnapshot();

        uint32_t newMaxTextures = CurrentMaxTextures;
        uint32_t newMaxSamplers = CurrentMaxSamplers;

        while (textures.Length > newMaxTextures)
        {
            newMaxTextures *= 2;
        }
        while (samplers.Length > newMaxSamplers)
        {
            newMaxSamplers *= 2;
        }
        if (
            newMaxTextures != CurrentMaxTextures
            || newMaxSamplers != CurrentMaxSamplers
            || !HasYuvSamplers(textures)
        )
        {
            GrowDescriptorPool(newMaxTextures, newMaxSamplers, textures);
        }

        // 1. Sampled and storage images
        FastList<VkDescriptorImageInfo> infoSampledImages = new(textures.Length);
        FastList<VkDescriptorImageInfo> infoStorageImages = new(textures.Length);
        // Only slots of YUV textures: the others have no view that matches their immutable sampler
        FastList<VkDescriptorImageInfo> infoYUVImages = [];
        FastList<uint32_t> yuvSlots = [];

        // use the dummy texture to avoid sparse array
        if (textures[0] is null)
        {
            _logger.LogError("Dummy texture image view is null, cannot create descriptor sets");
            return false;
        }
        var dummyImageView = textures[0]!.ImageView;

        for (var slot = 0; slot < textures.Length; ++slot)
        {
            var img = textures[slot];
            var view = img?.ImageView ?? VkImageView.Null;
            // The view is missing if the image was destroyed in the meantime
            if (img is null || view.IsNull)
            {
                // Insert dummy views to preserve pool-index → descriptor-slot alignment.
                // Skipping (continue) would compact the array and shift all subsequent
                // textures to the wrong descriptor slots, causing out-of-bounds accesses.
                infoSampledImages.Add(
                    new VkDescriptorImageInfo
                    {
                        sampler = VkSampler.Null,
                        imageView = dummyImageView,
                        imageLayout = VK.VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,
                    }
                );
                infoStorageImages.Add(
                    new VkDescriptorImageInfo
                    {
                        sampler = VkSampler.Null,
                        imageView = dummyImageView,
                        imageLayout = VK.VK_IMAGE_LAYOUT_GENERAL,
                    }
                );
                continue;
            }
            var storageView = img.ImageViewStorage;
            if (storageView.IsNull)
            {
                storageView = view;
            }
            // multisampled images cannot be directly accessed from shaders
            bool isTextureAvailable = img.SampleCount.HasAllFlags(VK.VK_SAMPLE_COUNT_1_BIT);
            bool isYUVImage = IsYuvImage(img);
            bool isSampledImage = isTextureAvailable && img.IsSampledImage && !isYUVImage;
            bool isStorageImage = isTextureAvailable && img.IsStorageImage;
            infoSampledImages.Add(
                new VkDescriptorImageInfo
                {
                    sampler = VkSampler.Null,
                    imageView = isSampledImage ? view : dummyImageView,
                    imageLayout = VK.VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,
                }
            );
            HxDebug.Assert(infoSampledImages.Last().imageView != VkImage.Null);
            infoStorageImages.Add(
                new VkDescriptorImageInfo
                {
                    sampler = VkSampler.Null,
                    imageView = isStorageImage ? storageView : dummyImageView,
                    imageLayout = VK.VK_IMAGE_LAYOUT_GENERAL,
                }
            );
            if (isYUVImage)
            {
                infoYUVImages.Add(
                    new VkDescriptorImageInfo
                    {
                        imageView = view,
                        imageLayout = VK.VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,
                    }
                );
                yuvSlots.Add((uint32_t)slot);
            }
        }

        // 2. Samplers
        FastList<VkDescriptorImageInfo> infoSamplers = new(samplers.Length);

        foreach (var sampler in samplers)
        {
            infoSamplers.Add(
                new VkDescriptorImageInfo
                {
                    sampler = sampler ? sampler : samplers[0],
                    imageView = VkImageView.Null,
                    imageLayout = VK.VK_IMAGE_LAYOUT_UNDEFINED,
                }
            );
        }

        unsafe
        {
            using var pSampledImages = infoSampledImages.GetInternalArray().Pin();

            using var pSamplers = infoSamplers.GetInternalArray().Pin();

            using var pStorageImages = infoStorageImages.GetInternalArray().Pin();

            using var pYUVImages = infoYUVImages.GetInternalArray().Pin();

            var write = new VkWriteDescriptorSet[(int)Bindings.NumBindings + yuvSlots.Count];
            uint32_t numWrites = 0;
            if (!infoSampledImages.Empty)
            {
                write[numWrites++] = new VkWriteDescriptorSet
                {
                    dstSet = VkDesSet,
                    dstBinding = (uint)Bindings.Textures,
                    dstArrayElement = 0,
                    descriptorCount = (uint32_t)infoSampledImages.Count,
                    descriptorType = VK.VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE,
                    pImageInfo = (VkDescriptorImageInfo*)pSampledImages.Pointer,
                };
            }

            if (!infoSamplers.Empty)
            {
                write[numWrites++] = new VkWriteDescriptorSet
                {
                    dstSet = VkDesSet,
                    dstBinding = (uint)Bindings.Samplers,
                    dstArrayElement = 0,
                    descriptorCount = (uint32_t)infoSamplers.Count,
                    descriptorType = VK.VK_DESCRIPTOR_TYPE_SAMPLER,
                    pImageInfo = (VkDescriptorImageInfo*)pSamplers.Pointer,
                };
            }

            if (!infoStorageImages.Empty)
            {
                write[numWrites++] = new VkWriteDescriptorSet
                {
                    dstSet = VkDesSet,
                    dstBinding = (uint)Bindings.StorageImages,
                    dstArrayElement = 0,
                    descriptorCount = (uint32_t)infoStorageImages.Count,
                    descriptorType = VK.VK_DESCRIPTOR_TYPE_STORAGE_IMAGE,
                    pImageInfo = (VkDescriptorImageInfo*)pStorageImages.Pointer,
                };
            }

            for (var i = 0; i < yuvSlots.Count; ++i)
            {
                write[numWrites++] = new VkWriteDescriptorSet
                {
                    dstSet = VkDesSet,
                    dstBinding = (uint)Bindings.YUVImages,
                    dstArrayElement = yuvSlots[i],
                    descriptorCount = 1,
                    descriptorType = VK.VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER,
                    pImageInfo = (VkDescriptorImageInfo*)pYUVImages.Pointer + i,
                };
            }

            // do not switch to the next descriptor set if there is nothing to update
            if (numWrites > 0)
            {
                Immediate!.Wait(Immediate.GetLastSubmitHandle());
                fixed (VkWriteDescriptorSet* pWrite = write)
                {
                    DeviceApi.vkUpdateDescriptorSets(numWrites, pWrite, 0, null);
                }
            }
        }
        return true;
    }

    public VkPipeline GetVkPipeline(RenderPipelineHandle handle, uint32_t viewMask)
    {
        var rps = RenderPipelinesPool.Get(handle);

        if (rps == null)
        {
            return VkPipeline.Null;
        }

        if (
            rps.LastDescriptorSetLayoutVersion != DescriptorSetLayoutVersion
            || rps.VewMask != viewMask
        )
        {
            // Frames in flight and the command buffer being recorded may still use them
            var oldPipeline = rps.Pipeline;
            var oldLayout = rps.PipelineLayout;
            if (oldPipeline.IsNotNull || oldLayout.IsNotNull)
            {
                DeferredTask(() =>
                {
                    unsafe
                    {
                        DeviceApi.vkDestroyPipeline(oldPipeline, null);
                        DeviceApi.vkDestroyPipelineLayout(oldLayout, null);
                    }
                });
            }
            rps.Pipeline = VkPipeline.Null;
            rps.PipelineLayout = VkPipelineLayout.Null;
            rps.LastDescriptorSetLayoutVersion = DescriptorSetLayoutVersion;
            rps.VewMask = viewMask;
        }

        if (rps.Pipeline != VkPipeline.Null)
        {
            return rps.Pipeline;
        }

        // build a new Vulkan pipeline

        VkPipelineLayout layout = VkPipelineLayout.Null;
        VkPipeline pipeline = VkPipeline.Null;

        var desc = rps.Desc;

        uint32_t numColorAttachments = rps.Desc.GetNumColorAttachments();
        unsafe
        {
            // Not all attachments are valid. We need to create color blend attachments only for active attachments
            var colorBlendAttachmentStates = new VkPipelineColorBlendAttachmentState[
                Constants.MAX_COLOR_ATTACHMENTS
            ];
            var colorAttachmentFormats = new VkFormat[Constants.MAX_COLOR_ATTACHMENTS];

            for (uint32_t i = 0; i != numColorAttachments; i++)
            {
                ref ColorAttachment attachment = ref desc.Colors[i];
                HxDebug.Assert(attachment.Format != Format.Invalid);
                colorAttachmentFormats[i] = attachment.Format.ToVk();
                if (!attachment.BlendEnabled)
                {
                    colorBlendAttachmentStates[i] = new VkPipelineColorBlendAttachmentState
                    {
                        blendEnable = VK_BOOL.False,
                        srcColorBlendFactor = VK.VK_BLEND_FACTOR_ONE,
                        dstColorBlendFactor = VK.VK_BLEND_FACTOR_ZERO,
                        colorBlendOp = VK.VK_BLEND_OP_ADD,
                        srcAlphaBlendFactor = VK.VK_BLEND_FACTOR_ONE,
                        dstAlphaBlendFactor = VK.VK_BLEND_FACTOR_ZERO,
                        alphaBlendOp = VK.VK_BLEND_OP_ADD,
                        colorWriteMask = (VkColorComponentFlags)(uint)attachment.WriteMask,
                    };
                }
                else
                {
                    colorBlendAttachmentStates[i] = new VkPipelineColorBlendAttachmentState
                    {
                        blendEnable = VK_BOOL.True,
                        srcColorBlendFactor = attachment.SrcRGBBlendFactor.ToVk(),
                        dstColorBlendFactor = attachment.DstRGBBlendFactor.ToVk(),
                        colorBlendOp = attachment.RgbBlendOp.ToVk(),
                        srcAlphaBlendFactor = attachment.SrcAlphaBlendFactor.ToVk(),
                        dstAlphaBlendFactor = attachment.DstAlphaBlendFactor.ToVk(),
                        alphaBlendOp = attachment.AlphaBlendOp.ToVk(),
                        colorWriteMask = (VkColorComponentFlags)(uint)attachment.WriteMask,
                    };
                }
            }

            var vertModule = desc.VertexShader
                ? ShaderModulesPool.Get(desc.VertexShader.Handle)
                : ShaderModuleState.Null;
            var tescModule = desc.TessControlShader
                ? ShaderModulesPool.Get(desc.TessControlShader.Handle)
                : ShaderModuleState.Null;
            var teseModule = desc.TessEvalShader
                ? ShaderModulesPool.Get(desc.TessEvalShader.Handle)
                : ShaderModuleState.Null;
            var geomModule = desc.GeometryShader
                ? ShaderModulesPool.Get(desc.GeometryShader.Handle)
                : ShaderModuleState.Null;
            var fragModule = desc.FragmentShader
                ? ShaderModulesPool.Get(desc.FragmentShader.Handle)
                : ShaderModuleState.Null;
            var taskModule = desc.TaskShader
                ? ShaderModulesPool.Get(desc.TaskShader.Handle)
                : ShaderModuleState.Null;
            var meshModule = desc.MeshShader
                ? ShaderModulesPool.Get(desc.MeshShader.Handle)
                : ShaderModuleState.Null;

            HxDebug.Assert(vertModule || meshModule);

            if (tescModule || teseModule || desc.PatchControlPoints > 0)
            {
                HxDebug.Assert(
                    tescModule && teseModule,
                    "Both tessellation control and evaluation shaders should be provided"
                );
                HxDebug.Assert(
                    desc.PatchControlPoints > 0
                        && desc.PatchControlPoints
                            <= _vkPhysicalDeviceProperties2
                                .properties
                                .limits
                                .maxTessellationPatchSize
                );
            }
            using var pBindings = rps.VkBindings.Pin(0, (int)rps.NumBindings);

            using var pAttributes = rps.VkAttributes.Pin(0, (int)rps.NumAttributes);

            VkPipelineVertexInputStateCreateInfo ciVertexInputState = new()
            {
                vertexBindingDescriptionCount = rps.NumBindings,
                pVertexBindingDescriptions =
                    rps.NumBindings > 0
                        ? (VkVertexInputBindingDescription*)pBindings.Pointer
                        : null,
                vertexAttributeDescriptionCount = rps.NumAttributes,
                pVertexAttributeDescriptions =
                    rps.NumAttributes > 0
                        ? (VkVertexInputAttributeDescription*)pAttributes.Pointer
                        : null,
            };

            var entries =
                stackalloc VkSpecializationMapEntry[Constants.SPECIALIZATION_CONSTANTS_MAX];
            using var pData = desc.SpecInfo.Data.Pin();
            VkSpecializationInfo si = HxVkUtils.GetPipelineShaderStageSpecializationInfo(
                desc.SpecInfo,
                entries,
                pData.Pointer
            );
            // create pipeline layout
            {
                uint32_t pushConstantsSize = 0;
                pushConstantsSize = vertModule.GetMaxPushConstantsSize(pushConstantsSize);
                pushConstantsSize = tescModule.GetMaxPushConstantsSize(pushConstantsSize);
                pushConstantsSize = teseModule.GetMaxPushConstantsSize(pushConstantsSize);
                pushConstantsSize = geomModule.GetMaxPushConstantsSize(pushConstantsSize);
                pushConstantsSize = fragModule.GetMaxPushConstantsSize(pushConstantsSize);
                pushConstantsSize = taskModule.GetMaxPushConstantsSize(pushConstantsSize);
                pushConstantsSize = meshModule.GetMaxPushConstantsSize(pushConstantsSize);

                // maxPushConstantsSize is guaranteed to be at least 128 bytes
                // https://www.khronos.org/registry/vulkan/specs/1.3/html/vkspec.html#features-limits
                // Table 32. Required Limits
                ref readonly var limits = ref GetVkPhysicalDeviceProperties().limits;
                if (!(pushConstantsSize <= limits.maxPushConstantsSize))
                {
                    _logger.LogError(
                        "Push constants size exceeded {SIZE} (max {MAX_SIZE} bytes)",
                        pushConstantsSize,
                        limits.maxPushConstantsSize
                    );
                }

                // duplicate for MoltenVK
                var dsls =
                    stackalloc VkDescriptorSetLayout[(int)KDescriptorSetInputAttachments + 1] {
                        VkDesSetLayout,
                        _dslInputAttachments,
                    };
                VkPushConstantRange range = new()
                {
                    stageFlags = rps.ShaderStageFlags,
                    offset = 0,
                    size = pushConstantsSize.GetAlignedSize(16),
                };
                VkPipelineLayoutCreateInfo ci = new()
                {
                    setLayoutCount = (KDescriptorSetInputAttachments + 1),
                    pSetLayouts = dsls,
                    pushConstantRangeCount = pushConstantsSize > 0 ? 1u : 0u,
                    pPushConstantRanges = pushConstantsSize > 0 ? &range : null,
                };
                DeviceApi.vkCreatePipelineLayout(&ci, null, &layout).CheckResult();
                if (GraphicsSettings.EnableDebug && !string.IsNullOrEmpty(desc.DebugName))
                {
                    this.SetDebugObjectName(
                        VK.VK_OBJECT_TYPE_PIPELINE_LAYOUT,
                        (nuint)layout.Handle,
                        $"[Vk.PipelineLayout]: {desc.DebugName}"
                    );
                }
            }

            VulkanPipelineBuilder
                .Create()
                .DynamicState(VK.VK_DYNAMIC_STATE_VIEWPORT)
                .DynamicState(VK.VK_DYNAMIC_STATE_SCISSOR)
                .DynamicState(VK.VK_DYNAMIC_STATE_DEPTH_BIAS)
                .DynamicState(VK.VK_DYNAMIC_STATE_BLEND_CONSTANTS)
                // from Vulkan 1.3 or VK_EXT_extended_dynamic_state
                .DynamicState(VK.VK_DYNAMIC_STATE_DEPTH_TEST_ENABLE)
                .DynamicState(VK.VK_DYNAMIC_STATE_DEPTH_WRITE_ENABLE)
                .DynamicState(VK.VK_DYNAMIC_STATE_DEPTH_COMPARE_OP)
                // from Vulkan 1.3 or VK_EXT_extended_dynamic_state2
                .DynamicState(VK.VK_DYNAMIC_STATE_DEPTH_BIAS_ENABLE)
                .DynamicState(VK.VK_DYNAMIC_STATE_COLOR_WRITE_ENABLE_EXT)
                .DynamicState(VK.VK_DYNAMIC_STATE_CULL_MODE)
                .PrimitiveTopology(desc.Topology.ToVk())
                .RasterizationSamples(
                    HxVkUtils.GetVulkanSampleCountFlags(
                        desc.SamplesCount,
                        GetFramebufferMSAABitMaskVK()
                    ),
                    desc.MinSampleShading
                )
                .PolygonMode(desc.PolygonMode.ToVk())
                .DepthClamp(desc.DepthClampEnabled)
                .StencilStateOps(
                    VK.VK_STENCIL_FACE_FRONT_BIT,
                    desc.FrontFaceStencil.StencilFailureOp.ToVk(),
                    desc.FrontFaceStencil.DepthStencilPassOp.ToVk(),
                    desc.FrontFaceStencil.DepthFailureOp.ToVk(),
                    desc.FrontFaceStencil.StencilCompareOp.ToVk()
                )
                .StencilStateOps(
                    VK.VK_STENCIL_FACE_BACK_BIT,
                    desc.BackFaceStencil.StencilFailureOp.ToVk(),
                    desc.BackFaceStencil.DepthStencilPassOp.ToVk(),
                    desc.BackFaceStencil.DepthFailureOp.ToVk(),
                    desc.BackFaceStencil.StencilCompareOp.ToVk()
                )
                .StencilMasks(
                    VK.VK_STENCIL_FACE_FRONT_BIT,
                    desc.FrontFaceStencil.ReadMask,
                    desc.FrontFaceStencil.WriteMask,
                    desc.FrontFaceStencil.Reference
                )
                .StencilMasks(
                    VK.VK_STENCIL_FACE_BACK_BIT,
                    desc.BackFaceStencil.ReadMask,
                    desc.BackFaceStencil.WriteMask,
                    desc.BackFaceStencil.Reference
                )
                .ShaderStage(
                    taskModule
                        ? HxVkUtils.GetPipelineShaderStageCreateInfo(
                            VK.VK_SHADER_STAGE_TASK_BIT_EXT,
                            taskModule!.ShaderModule,
                            desc.EntryPointTask.ToVkUtf8ReadOnlyString(),
                            &si
                        )
                        : new VkPipelineShaderStageCreateInfo { module = VkShaderModule.Null }
                )
                .ShaderStage(
                    meshModule
                        ? HxVkUtils.GetPipelineShaderStageCreateInfo(
                            VK.VK_SHADER_STAGE_MESH_BIT_EXT,
                            meshModule!.ShaderModule,
                            desc.EntryPointMesh.ToVkUtf8ReadOnlyString(),
                            &si
                        )
                        : HxVkUtils.GetPipelineShaderStageCreateInfo(
                            VK.VK_SHADER_STAGE_VERTEX_BIT,
                            vertModule!.ShaderModule,
                            desc.EntryPointVert.ToVkUtf8ReadOnlyString(),
                            &si
                        )
                )
                .ShaderStage(
                    HxVkUtils.GetPipelineShaderStageCreateInfo(
                        VK.VK_SHADER_STAGE_FRAGMENT_BIT,
                        fragModule!.ShaderModule,
                        desc.EntryPointFrag.ToVkUtf8ReadOnlyString(),
                        &si
                    )
                )
                .ShaderStage(
                    tescModule
                        ? HxVkUtils.GetPipelineShaderStageCreateInfo(
                            VK.VK_SHADER_STAGE_TESSELLATION_CONTROL_BIT,
                            tescModule!.ShaderModule,
                            desc.EntryPointTesc.ToVkUtf8ReadOnlyString(),
                            &si
                        )
                        : new VkPipelineShaderStageCreateInfo { module = VkShaderModule.Null }
                )
                .ShaderStage(
                    teseModule
                        ? HxVkUtils.GetPipelineShaderStageCreateInfo(
                            VK.VK_SHADER_STAGE_TESSELLATION_EVALUATION_BIT,
                            teseModule!.ShaderModule,
                            desc.EntryPointTese.ToVkUtf8ReadOnlyString(),
                            &si
                        )
                        : new VkPipelineShaderStageCreateInfo { module = VkShaderModule.Null }
                )
                .ShaderStage(
                    geomModule
                        ? HxVkUtils.GetPipelineShaderStageCreateInfo(
                            VK.VK_SHADER_STAGE_GEOMETRY_BIT,
                            geomModule!.ShaderModule,
                            desc.EntryPointGeom.ToVkUtf8ReadOnlyString(),
                            &si
                        )
                        : new VkPipelineShaderStageCreateInfo { module = VkShaderModule.Null }
                )
                .CullMode(desc.CullMode.ToVk())
                .FrontFace(desc.FrontFaceWinding.ToVk())
                .VertexInputState(ciVertexInputState)
                .ViewMask(viewMask)
                .ColorAttachments(
                    colorBlendAttachmentStates,
                    colorAttachmentFormats,
                    numColorAttachments
                )
                .DepthAttachmentFormat(desc.DepthFormat.ToVk())
                .StencilAttachmentFormat(desc.StencilFormat.ToVk())
                .PatchControlPoints(desc.PatchControlPoints)
                .AlphaToCoverage(desc.AlphaToCoverageEnabled)
                .Build(this, PipelineCache, layout, out pipeline, desc.DebugName);

            rps.Pipeline = pipeline;
            rps.PipelineLayout = layout;

            return pipeline;
        }
    }

    public VkPipeline GetVkPipeline(in ComputePipelineHandle handle)
    {
        var cps = ComputePipelinesPool.Get(handle);

        if (cps is null)
        {
            return VkPipeline.Null;
        }

        CheckAndUpdateDescriptorSets();

        if (cps.LastDescriptorSetLayoutVersion != DescriptorSetLayoutVersion)
        {
            var pipeline = cps.Pipeline;
            DeferredTask(
                () =>
                {
                    unsafe
                    {
                        DeviceApi.vkDestroyPipeline(pipeline, null);
                    }
                },
                SubmitHandle.Null
            );
            var layout = cps.PipelineLayout;
            DeferredTask(
                () =>
                {
                    unsafe
                    {
                        DeviceApi.vkDestroyPipelineLayout(layout, null);
                    }
                },
                SubmitHandle.Null
            );
            cps.Pipeline = VkPipeline.Null;
            cps.PipelineLayout = VkPipelineLayout.Null;
            cps.LastDescriptorSetLayoutVersion = DescriptorSetLayoutVersion;
        }

        if (cps.Pipeline == VkPipeline.Null)
        {
            var sm = ShaderModulesPool.Get(cps.Desc.ComputeShader.Handle);

            HxDebug.Assert(sm is not null && sm.Valid);
            unsafe
            {
                var entries =
                    stackalloc VkSpecializationMapEntry[Constants.SPECIALIZATION_CONSTANTS_MAX];
                using var pData = cps.Desc.SpecInfo.Data.Pin();
                var siComp = HxVkUtils.GetPipelineShaderStageSpecializationInfo(
                    cps.Desc.SpecInfo,
                    entries,
                    pData.Pointer
                );

                // create pipeline layout
                {
                    // duplicate for MoltenVK
                    var dsls =
                        stackalloc VkDescriptorSetLayout[4] {
                            VkDesSetLayout,
                            VkDesSetLayout,
                            VkDesSetLayout,
                            VkDesSetLayout,
                        };
                    VkPushConstantRange range = new()
                    {
                        stageFlags = VK.VK_SHADER_STAGE_COMPUTE_BIT,
                        offset = 0,
                        size = sm!.PushConstantsSize,
                    };
                    VkPipelineLayoutCreateInfo ci = new()
                    {
                        setLayoutCount = 4,
                        pSetLayouts = dsls,
                        pushConstantRangeCount = range.size > 0 ? 1u : 0u,
                        pPushConstantRanges = range.size > 0 ? &range : null,
                    };
                    DeviceApi.vkCreatePipelineLayout(&ci, null, out cps.PipelineLayout)
                        .CheckResult();
                    if (GraphicsSettings.EnableDebug && !string.IsNullOrEmpty(cps.Desc.DebugName))
                    {
                        this.SetDebugObjectName(
                            VK.VK_OBJECT_TYPE_PIPELINE_LAYOUT,
                            (nuint)cps.PipelineLayout,
                            $"[Vk.PipelineLayout]: {cps.Desc.DebugName}"
                        );
                    }
                }
                {
                    VkUtf8ReadOnlyString pEntryPoint = cps.Desc.EntryPoint.ToVkUtf8ReadOnlyString();
                    VkComputePipelineCreateInfo ci = new()
                    {
                        flags = 0,
                        stage = HxVkUtils.GetPipelineShaderStageCreateInfo(
                            VK.VK_SHADER_STAGE_COMPUTE_BIT,
                            sm.ShaderModule,
                            pEntryPoint,
                            &siComp
                        ),
                        layout = cps.PipelineLayout,
                        basePipelineHandle = VkPipeline.Null,
                        basePipelineIndex = -1,
                    };
                    VkPipeline pipeline = VkPipeline.Null;
                    DeviceApi.vkCreateComputePipelines(PipelineCache, 1, &ci, null, &pipeline)
                        .CheckResult();
                    cps.Pipeline = pipeline;
                    if (GraphicsSettings.EnableDebug && !string.IsNullOrEmpty(cps.Desc.DebugName))
                    {
                        this.SetDebugObjectName(
                            VK.VK_OBJECT_TYPE_PIPELINE,
                            (nuint)cps.Pipeline,
                            $"[Vk.Pipeline]: {cps.Desc.DebugName}"
                        );
                    }
                }
            }
        }
        return cps.Pipeline;
    }

    protected override ResultCode OnTearingDown()
    {
        unsafe
        {
            if (_immediate is not null)
            {
                WaitDeviceIdle();
            }
            Disposer.DisposeAndRemove(ref _transferQueue);
            Disposer.DisposeAndRemove(ref _stagingDevice);
            _dummyTexture?.Dispose();
            _defaultSampler?.Dispose();
            foreach (ref var data in _ycbcrConversionData.AsSpan())
            {
                data.Sampler?.Dispose();
            }

            // The function tables are missing if the initialization failed early
            DeviceApi?.vkDestroySemaphore(TimelineSemaphore, null);

            Disposer.DisposeAndRemove(ref _swapchain);
            WaitDeferredTasks();

            if (ShaderModulesPool.Count > 0)
            {
                _logger.LogWarning("Leaked {COUNT} shader modules", ShaderModulesPool.Count);
                ShaderModulesPool.Clear();
            }
            if (RenderPipelinesPool.Count > 0)
            {
                HxDebug.Assert(false, $"Leaked {RenderPipelinesPool.Count} render pipelines");
                _logger.LogWarning("Leaked {COUNT} render pipelines", RenderPipelinesPool.Count);
                RenderPipelinesPool.Clear();
            }
            if (ComputePipelinesPool.Count > 0)
            {
                HxDebug.Assert(false, $"Leaked {ComputePipelinesPool.Count} compute pipelines");
                _logger.LogWarning("Leaked {COUNT} compute pipelines", ComputePipelinesPool.Count);
                ComputePipelinesPool.Clear();
            }
            if (SamplersPool.Count > 0)
            {
                // the dummy value is owned by the context
                _logger.LogWarning("Leaked {COUNT} samplers", SamplersPool.Count - 1);
                SamplersPool.Clear();
            }
            if (TexturesPool.Count > 0)
            {
                _logger.LogWarning("Leaked {COUNT} textures", TexturesPool.Count);
                TexturesPool.Clear();
            }
            if (BuffersPool.Count > 0)
            {
                _logger.LogWarning("Leaked {COUNT} buffers", BuffersPool.Count);
                BuffersPool.Clear();
            }
            WaitDeferredTasks();
            Disposer.DisposeAndRemove(ref _uploadImmediate);
            Disposer.DisposeAndRemove(ref _immediate);

            DeviceApi?.vkDestroyDescriptorSetLayout(VkDesSetLayout, null);
            DeviceApi?.vkDestroyDescriptorSetLayout(_dslInputAttachments, null);
            DeviceApi?.vkDestroyDescriptorPool(VkDesPool, null);
            // The image views, samplers and layouts using the conversions are gone by now
            foreach (ref var data in _ycbcrConversionData.AsSpan())
            {
                if (data.Info.conversion != VkSamplerYcbcrConversion.Null)
                {
                    DeviceApi?.vkDestroySamplerYcbcrConversion(data.Info.conversion, null);
                }
                data = default;
            }
            if (_vkSurface != VkSurfaceKHR.Null)
            {
                InstanceApi.vkDestroySurfaceKHR(_vkSurface, null);
            }
            DeviceApi?.vkDestroyPipelineCache(PipelineCache, null);
            if (UseVmaAllocator)
            {
                Vma.vmaDestroyAllocator(VmaAllocator);
            }

            DeviceApi?.vkDestroyDevice(null);
            if (_debugMessenger != VkDebugUtilsMessengerEXT.Null)
            {
                InstanceApi.vkDestroyDebugUtilsMessengerEXT(_debugMessenger, null);
                _debugMessenger = VkDebugUtilsMessengerEXT.Null;
            }
            InstanceApi?.vkDestroyInstance(null);
            _vkInstance = VkInstance.Null;
            // The messenger used them until here
            Disposer.DisposeAndRemove(ref _validationSettings);
        }
        return ResultCode.Ok;
    }

    private void VerifyRequiredDeviceExtensions()
    {
        foreach (var ext in _deviceExtensions)
        {
            if (!_supportedExtensions.Contains(ext))
            {
                throw new InvalidOperationException(
                    $"Vulkan: Physical device does not support the {ext} extension."
                );
            }
        }
    }
}
