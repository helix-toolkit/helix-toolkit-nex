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

        var timeout = Assert.ThrowsExactly<GpuWaitTimeoutException>(() =>
            VulkanWait.ThrowIfFailed(VkResult.Timeout)
        );
        Assert.IsTrue(VulkanFault.IsFatal(timeout));

        var lost = Assert.ThrowsExactly<VkException>(() =>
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
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
            GraphicsSettings.GpuWaitTimeout = TimeSpan.Zero
        );
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
            GraphicsSettings.GpuWaitTimeout = TimeSpan.FromSeconds(-5)
        );
    }

    [TestMethod]
    [TestCategory("GPURequired")]
    public unsafe void ForFences_NeverSignaled_TimesOut()
    {
        using var context = VulkanBuilder.CreateHeadless(new VulkanContextConfig());
        var deviceApi = ((VulkanContext)context).DeviceApi;
        VkFenceCreateInfo info = new();
        VkFence fence;
        deviceApi.vkCreateFence(&info, null, &fence).CheckResult();
        var previous = GraphicsSettings.GpuWaitTimeout;
        try
        {
            GraphicsSettings.GpuWaitTimeout = TimeSpan.FromMilliseconds(50);
            GpuWaitTimeoutException? thrown = null;
            try
            {
                VulkanWait.ForFences(deviceApi, 1, &fence);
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
            deviceApi.vkDestroyFence(fence, null);
        }
    }
}
