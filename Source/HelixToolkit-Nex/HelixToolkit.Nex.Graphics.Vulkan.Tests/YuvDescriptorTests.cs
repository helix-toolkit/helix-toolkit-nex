using Vortice.Vulkan;

namespace HelixToolkit.Nex.Tests.Vulkan;

/// <summary>
/// Descriptors of multi-planar textures, whose samplers are part of the descriptor set layout.
/// </summary>
[TestClass]
[TestCategory("GPURequired")]
public sealed class YuvDescriptorTests
{
    private static VulkanContext CreateContext() =>
        (VulkanContext)
            VulkanBuilder.CreateHeadless(
                new VulkanContextConfig { TerminateOnValidationError = true }
            );

    private static TextureResource CreateTexture(VulkanContext context, Format format)
    {
        var result = context.CreateTexture(
            new TextureDesc
            {
                Type = TextureType.Texture2D,
                Format = format,
                Dimensions = new(16, 16, 1),
                Usage = TextureUsageBits.Sampled,
            },
            out var texture,
            "Texture"
        );
        if (result == ResultCode.NotSupported)
        {
            Assert.Inconclusive($"The device does not support {format}.");
        }
        result.CheckResult();
        return texture;
    }

    /// <summary>
    /// Not all devices can bind the planes separately. The others need one allocation for all of them.
    /// </summary>
    [TestMethod]
    [DataRow(Format.YUV_NV12)]
    [DataRow(Format.YUV_420p)]
    public void ImageWithoutDisjointPlanes_FreesItsMemory(Format format)
    {
        // Reports memory that was not freed when it is disposed
        using var context = CreateContext();
        CreateTexture(context, format).Dispose();
        using var image = new VulkanImage(
            context,
            VkImageUsageFlags.Sampled,
            new VkExtent3D(16, 16, 1),
            VkImageType.Image2D,
            format.ToVk(),
            VkSampleCountFlags.Count1,
            1,
            1,
            false,
            false,
            "Image"
        );
        Assert.AreEqual(
            ResultCode.Ok,
            image.Create(
                VkImageCreateFlags.MutableFormat,
                VkMemoryPropertyFlags.DeviceLocal,
                new VkComponentMapping(),
                VkImageViewType.Image2D,
                context.GetOrCreateYcbcrConversionInfo(format),
                isDisjoint: false,
                isMultiPlanar: true
            )
        );
    }

    [TestMethod]
    public void TextureCreatedAfterAYuvTexture_FitsTheDescriptorSet()
    {
        using var context = CreateContext();
        using var yuv = CreateTexture(context, Format.YUV_NV12);
        context.CheckAndUpdateDescriptorSets();
        var layout = context.VkDesSetLayout;

        using var other = CreateTexture(context, Format.RGBA_UN8);
        context.CheckAndUpdateDescriptorSets();

        Assert.AreEqual(layout, context.VkDesSetLayout, "All pipelines would be created again.");
    }

    [TestMethod]
    public void YuvTextureAfterAFreeSlot_FitsTheDescriptorSet()
    {
        using var context = CreateContext();
        var freed = CreateTexture(context, Format.RGBA_UN8);
        using var yuv = CreateTexture(context, Format.YUV_NV12);
        using var other = CreateTexture(context, Format.YUV_420p);
        freed.Dispose();

        context.CheckAndUpdateDescriptorSets();
    }

    [TestMethod]
    public void SlotReusedByAnotherYuvFormat_GetsItsSampler()
    {
        using var context = CreateContext();
        using var first = CreateTexture(context, Format.YUV_NV12);
        var second = CreateTexture(context, Format.YUV_NV12);
        var slot = second.Handle.Index;
        context.CheckAndUpdateDescriptorSets();
        var layout = context.VkDesSetLayout;
        second.Dispose();

        using var other = CreateTexture(context, Format.YUV_420p);
        context.CheckAndUpdateDescriptorSets();

        Assert.AreEqual(slot, other.Handle.Index);
        Assert.AreNotEqual(layout, context.VkDesSetLayout);
    }

    [TestMethod]
    [DataRow(Format.YUV_NV12)]
    [DataRow(Format.YUV_420p)]
    public unsafe void YuvTexture_AcceptsData(Format format)
    {
        using var context = CreateContext();
        using var texture = CreateTexture(context, format);
        var data = new byte[16 * 16 * 3 / 2];
        fixed (byte* pData = data)
        {
            var result = context.Upload(
                texture,
                new TextureRangeDesc { Dimensions = new(16, 16, 1) },
                (nint)pData,
                (uint)data.Length
            );
            Assert.AreEqual(ResultCode.Ok, result);
        }
        context.CheckAndUpdateDescriptorSets();
    }

    [TestMethod]
    [Timeout(60000)]
    public void YuvTexturesCreatedOnSeveralThreads_AreAllAdded()
    {
        using (var probe = CreateContext())
        {
            // Skips the test if the device does not support them
            CreateTexture(probe, Format.YUV_NV12).Dispose();
            CreateTexture(probe, Format.YUV_420p).Dispose();
        }
        using var context = CreateContext();
        var creating = Enumerable
            .Range(0, 4)
            .Select(thread =>
                // Not on the thread pool, which other tests need meanwhile
                Task.Factory.StartNew(
                    () =>
                        Enumerable
                            .Range(0, 10)
                            .Select(i =>
                                CreateTexture(
                                    context,
                                    (thread + i) % 2 == 0 ? Format.YUV_NV12 : Format.YUV_420p
                                )
                            )
                            .ToArray(),
                    TaskCreationOptions.LongRunning
                )
            )
            .ToArray();
        while (!Task.WaitAll(creating, 0))
        {
            context.CheckAndUpdateDescriptorSets();
        }
        context.CheckAndUpdateDescriptorSets();

        Assert.IsFalse(context.AwaitingCreation);
        foreach (var texture in creating.SelectMany(task => task.Result))
        {
            texture.Dispose();
        }
    }
}
