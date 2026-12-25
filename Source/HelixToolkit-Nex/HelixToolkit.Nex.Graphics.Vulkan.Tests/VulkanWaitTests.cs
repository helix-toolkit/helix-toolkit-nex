using Vortice.Vulkan;
using VK = Vortice.Vulkan.Vulkan;

namespace HelixToolkit.Nex.Tests.Vulkan;

/// <summary>
/// CPU waits must end when the GPU does not signal completion (issue #180).
/// </summary>
[TestClass]
[DoNotParallelize] // Changes the global timeout
public sealed class VulkanWaitTests
{
    [TestMethod]
    public void ThrowIfFailed_DistinguishesTimeoutAndDeviceLoss()
    {
        VulkanWait.ThrowIfFailed(VkResult.Success);

        var timeout = Assert.ThrowsException<GpuWaitTimeoutException>(() =>
            VulkanWait.ThrowIfFailed(VkResult.Timeout)
        );
        Assert.IsTrue(VulkanFault.IsFatal(timeout));

        var lost = Assert.ThrowsException<VkException>(() =>
            VulkanWait.ThrowIfFailed(VkResult.ErrorDeviceLost)
        );
        Assert.AreEqual(VkResult.ErrorDeviceLost, lost.Result);
        Assert.IsTrue(VulkanFault.IsFatal(lost));

        Assert.IsFalse(VulkanFault.IsFatal(new VkException(VkResult.ErrorOutOfHostMemory)));
        Assert.IsFalse(VulkanFault.IsFatal(new InvalidOperationException()));
    }

    [TestMethod]
    public void GpuWaitTimeout_RejectsNonPositiveValues()
    {
        Assert.AreEqual(TimeSpan.FromSeconds(10), GraphicsSettings.GpuWaitTimeout);
        Assert.ThrowsException<ArgumentOutOfRangeException>(() =>
            GraphicsSettings.GpuWaitTimeout = TimeSpan.Zero
        );
        Assert.ThrowsException<ArgumentOutOfRangeException>(() =>
            GraphicsSettings.GpuWaitTimeout = TimeSpan.FromSeconds(-5)
        );
    }

    [TestMethod]
    [TestCategory("GPURequired")]
    public unsafe void ForFences_NeverSignaled_TimesOut()
    {
        using var context = VulkanBuilder.CreateHeadless(new VulkanContextConfig());
        var device = ((VulkanContext)context).GetVkDevice();
        VkFenceCreateInfo info = new();
        VkFence fence;
        VK.vkCreateFence(device, &info, null, &fence).CheckResult();
        var previous = GraphicsSettings.GpuWaitTimeout;
        try
        {
            GraphicsSettings.GpuWaitTimeout = TimeSpan.FromMilliseconds(50);
            GpuWaitTimeoutException? thrown = null;
            try
            {
                VulkanWait.ForFences(device, 1, &fence);
            }
            catch (GpuWaitTimeoutException ex)
            {
                thrown = ex;
            }
            Assert.IsNotNull(thrown);
        }
        finally
        {
            GraphicsSettings.GpuWaitTimeout = previous;
            VK.vkDestroyFence(device, fence, null);
        }
    }
}
