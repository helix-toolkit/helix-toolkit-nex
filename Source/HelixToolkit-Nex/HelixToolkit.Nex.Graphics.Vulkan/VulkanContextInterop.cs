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
}
