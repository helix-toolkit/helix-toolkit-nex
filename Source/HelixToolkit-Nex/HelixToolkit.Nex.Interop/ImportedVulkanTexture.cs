using HelixToolkit.Nex.Graphics.Vulkan;
using Vortice.Vulkan;
using TextureHandle = HelixToolkit.Nex.Handle<HelixToolkit.Nex.Graphics.Texture>;
using VK = Vortice.Vulkan.Vulkan;

namespace HelixToolkit.Nex.Interop;

/// <summary>
/// Result of importing a shared DirectX texture into Vulkan.
/// Owns the VkImage, VkDeviceMemory, VkImageView, and TextureHandle.
/// The VulkanImage wrapper is created with isOwningVkImage = false so that
/// Pool.Destroy only cleans up the wrapper's image views — the actual Vulkan
/// resources are freed here in Dispose().
/// </summary>
public sealed class ImportedVulkanTexture : IDisposable
{
    private readonly VulkanContext _ctx;
    private VkImage _image;
    private VkDeviceMemory _memory;
    private VkImageView _imageView;
    private TextureHandle _handle;
    private bool _disposed;

    /// <summary>
    /// The texture handle registered in the engine's TexturesPool.
    /// </summary>
    public TextureHandle Handle => _handle;

    /// <summary>
    /// The imported VkImage backed by shared DirectX memory.
    /// </summary>
    public VkImage Image => _image;

    /// <summary>
    /// The VkDeviceMemory allocated via ImportMemoryWin32HandleInfoKHR.
    /// </summary>
    public VkDeviceMemory Memory => _memory;

    /// <summary>
    /// The VkImageView created for the imported image.
    /// </summary>
    public VkImageView ImageView => _imageView;

    internal ImportedVulkanTexture(
        VulkanContext ctx,
        VkImage image,
        VkDeviceMemory memory,
        VkImageView imageView,
        TextureHandle handle
    )
    {
        _ctx = ctx;
        _image = image;
        _memory = memory;
        _imageView = imageView;
        _handle = handle;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        var deviceApi = _ctx.DeviceApi;

        // Destroy the texture handle in the pool first (this disposes the VulkanImage wrapper,
        // which only destroys its own image views since isOwningVkImage = false).
        if (_handle.Valid)
        {
            _ctx.TexturesPool.Destroy(_handle);
            _handle = TextureHandle.Null;
        }

        // Now destroy the Vulkan resources we own, unless the GPU still renders to them. Then it happens
        // after the last submit, or never if the GPU hangs.
        var (imageView, image, memory) = (_imageView, _image, _memory);
        _imageView = VkImageView.Null;
        _image = VkImage.Null;
        _memory = VkDeviceMemory.Null;
        _ctx.RunWhenUnused(() =>
        {
            unsafe
            {
                if (imageView.IsNotNull)
                {
                    deviceApi.vkDestroyImageView(imageView, null);
                }

                if (image.IsNotNull)
                {
                    deviceApi.vkDestroyImage(image, null);
                }

                if (memory.IsNotNull)
                {
                    deviceApi.vkFreeMemory(memory, null);
                }
            }
        });
    }
}
