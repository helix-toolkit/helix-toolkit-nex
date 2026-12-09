using HelixToolkit.Nex.Graphics;

namespace HelixToolkit.Nex.Graphics.Vulkan;

/// <summary>
/// Public accessors for Vulkan context information needed by the interop layers.
/// </summary>
public static class VulkanContextInterop
{
    /// <summary>
    /// Gets the LUID of the physical device selected by the context, or <c>null</c> when the
    /// context is not a Vulkan context or the driver does not expose a valid LUID.
    /// </summary>
    public static byte[]? GetPhysicalDeviceLuid(IContext context) =>
        context is VulkanContext { PhysicalDeviceLuid: { Length: 8 } luid } ? luid : null;

    /// <summary>
    /// Gets whether the context's Vulkan device has <c>VK_KHR_win32_keyed_mutex</c> enabled.
    /// </summary>
    /// <remarks>
    /// This reflects the extension actually enabled on the device (including extensions forced
    /// through <c>VulkanContextConfig.ExtensionsDevice</c>), not just driver support. It is the
    /// capability the interop layer must check before passing a
    /// <c>VkWin32KeyedMutexAcquireReleaseInfoKHR</c> structure to <c>vkQueueSubmit</c>.
    /// </remarks>
    public static bool HasWin32KeyedMutex(IContext context) =>
        context is VulkanContext { HasWin32KeyedMutex: true };
}
