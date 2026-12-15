using Vortice.Vulkan;

namespace HelixToolkit.Nex.Tests.Vulkan;

/// <summary>
/// Unit tests for <see cref="VulkanImmediateCommands.ThrowIfSubmitFailed"/>.
/// </summary>
[TestClass]
public sealed class VulkanImmediateCommandsSubmitResultTests
{
    [TestMethod]
    public void ThrowIfSubmitFailed_Success_DoesNotThrow()
    {
        VulkanImmediateCommands.ThrowIfSubmitFailed(VkResult.Success);
    }

    [TestMethod]
    [DataRow(VkResult.Timeout)]
    [DataRow(VkResult.NotReady)]
    [DataRow(VkResult.ErrorDeviceLost)]
    [DataRow(VkResult.ErrorOutOfDeviceMemory)]
    public void ThrowIfSubmitFailed_NonSuccessResult_ThrowsVkException(VkResult result)
    {
        var ex = Assert.ThrowsException<VkException>(() =>
            VulkanImmediateCommands.ThrowIfSubmitFailed(result)
        );
        Assert.AreEqual(result, ex.Result);
    }
}
