namespace HelixToolkit.Nex.Tests.Vulkan;

[TestClass]
[TestCategory("GPURequired")]
public sealed class VulkanContextCreationTests
{
    /// <summary>
    /// The names of layers and extensions used to point into an array that the garbage collector could
    /// reuse. A collection at the wrong time disabled the validation layers of the new context, and with
    /// them the function pointers other contexts depend on.
    /// </summary>
    [TestMethod]
    public void GarbageCollections_DoNotAffectLayersAndExtensions()
    {
        var config = new VulkanContextConfig { TerminateOnValidationError = true };
        using var reference = (VulkanContext)VulkanBuilder.CreateHeadless(config);
        using var stop = new CancellationTokenSource();
        var collector = Task.Factory.StartNew(
            () =>
            {
                while (!stop.IsCancellationRequested)
                {
                    // Overwrites the freed memory
                    for (var i = 0; i < 200; ++i)
                    {
                        new byte[4096].AsSpan().Fill(0x7f);
                    }
                    GC.Collect();
                }
            },
            TaskCreationOptions.LongRunning
        );
        try
        {
            for (var i = 0; i < 8; ++i)
            {
                using var context = (VulkanContext)
                    VulkanBuilder.CreateHeadless(
                        new VulkanContextConfig { TerminateOnValidationError = true }
                    );
                CollectionAssert.AreEqual(
                    reference.InstanceLayers.ToArray(),
                    context.InstanceLayers.ToArray()
                );
                CollectionAssert.AreEquivalent(
                    reference.InstanceExtensions.ToArray(),
                    context.InstanceExtensions.ToArray()
                );
            }
        }
        finally
        {
            stop.Cancel();
            collector.Wait();
        }
    }
}
