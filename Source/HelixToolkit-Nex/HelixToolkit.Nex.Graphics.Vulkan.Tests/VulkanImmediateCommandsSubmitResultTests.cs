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

    [TestMethod]
    public void ClearOneShotSemaphores_ClearsHandlesAndValues_PreservesStageMasks()
    {
        var wait = new VkSemaphoreSubmitInfo
        {
            semaphore = new VkSemaphore(0x11),
            value = 7,
            stageMask = VkPipelineStageFlags2.AllCommands,
        };
        var signal = new VkSemaphoreSubmitInfo
        {
            semaphore = new VkSemaphore(0x22),
            value = 9,
            stageMask = VkPipelineStageFlags2.AllCommands,
        };
        var present = new VkSemaphoreSubmitInfo
        {
            semaphore = new VkSemaphore(0x33),
            value = 3,
            stageMask = VkPipelineStageFlags2.AllCommands,
        };

        VulkanImmediateCommands.ClearOneShotSemaphores(ref wait, ref signal, ref present);

        Assert.AreEqual(VkSemaphore.Null, wait.semaphore);
        Assert.AreEqual(0UL, wait.value);
        Assert.AreEqual(VkPipelineStageFlags2.AllCommands, wait.stageMask);

        Assert.AreEqual(VkSemaphore.Null, signal.semaphore);
        Assert.AreEqual(0UL, signal.value);
        Assert.AreEqual(VkPipelineStageFlags2.AllCommands, signal.stageMask);

        Assert.AreEqual(VkSemaphore.Null, present.semaphore);
        Assert.AreEqual(0UL, present.value);
        Assert.AreEqual(VkPipelineStageFlags2.AllCommands, present.stageMask);
    }

    [TestMethod]
    public void ImageLayoutRollbackTracker_Rollback_RestoresFirstRecordedLayout()
    {
        var tracker = new ImageLayoutRollbackTracker();
        var img1 = new VulkanImage { ImageLayout = VkImageLayout.Undefined };
        var img2 = new VulkanImage { ImageLayout = VkImageLayout.ColorAttachmentOptimal };

        tracker.RecordBeforeTransition(img1);
        img1.ImageLayout = VkImageLayout.TransferDstOptimal;
        tracker.RecordBeforeTransition(img1);
        img1.ImageLayout = VkImageLayout.ShaderReadOnlyOptimal;

        tracker.RecordBeforeTransition(img2);
        img2.ImageLayout = VkImageLayout.ShaderReadOnlyOptimal;

        Assert.AreEqual(2, tracker.Count);

        tracker.Rollback();

        Assert.AreEqual(VkImageLayout.Undefined, img1.ImageLayout);
        Assert.AreEqual(VkImageLayout.ColorAttachmentOptimal, img2.ImageLayout);
        Assert.AreEqual(0, tracker.Count);
    }

    [TestMethod]
    public void ImageLayoutRollbackTracker_Commit_PreservesTransitionedLayouts()
    {
        var tracker = new ImageLayoutRollbackTracker();
        var img = new VulkanImage { ImageLayout = VkImageLayout.Undefined };

        tracker.RecordBeforeTransition(img);
        img.ImageLayout = VkImageLayout.ShaderReadOnlyOptimal;

        tracker.Commit();
        tracker.Rollback();

        Assert.AreEqual(VkImageLayout.ShaderReadOnlyOptimal, img.ImageLayout);
        Assert.AreEqual(0, tracker.Count);
    }
}
