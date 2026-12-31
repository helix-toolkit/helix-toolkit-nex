namespace HelixToolkit.Nex.Graphics.Vulkan;

/// <summary>
/// CPU waits for GPU work, limited by <see cref="GraphicsSettings.GpuWaitTimeout"/>.
/// </summary>
internal static class VulkanWait
{
    /// <summary>
    /// Gets the configured timeout in the nanoseconds Vulkan expects.
    /// </summary>
    public static ulong TimeoutNanoseconds
    {
        get
        {
            var timeout = GraphicsSettings.GpuWaitTimeout;
            return timeout == Timeout.InfiniteTimeSpan
                ? ulong.MaxValue
                : (ulong)timeout.Ticks * TimeSpan.NanosecondsPerTick;
        }
    }

    /// <summary>
    /// Waits until all fences are signaled.
    /// </summary>
    /// <exception cref="GpuWaitTimeoutException">The fences were not signaled in time.</exception>
    /// <exception cref="VkException">The wait failed, for example because the device was lost.</exception>
    public static unsafe void ForFences(VkDeviceApi deviceApi, uint count, VkFence* fences)
    {
        ThrowIfFailed(
            deviceApi.vkWaitForFences(count, fences, VkBool32.True, TimeoutNanoseconds)
        );
    }

    /// <summary>
    /// Ensures a wait result is <see cref="VkResult.Success"/>. <c>CheckResult()</c> is not enough:
    /// <see cref="VkResult.Timeout"/> is not an error code, so it would pass as a completed wait.
    /// </summary>
    public static void ThrowIfFailed(VkResult result)
    {
        if (result == VkResult.Success)
        {
            return;
        }
        if (result == VkResult.Timeout)
        {
            throw new GpuWaitTimeoutException(
                $"The GPU did not complete the submitted work within {GraphicsSettings.GpuWaitTimeout}."
            );
        }
        throw new VkException(result, $"Waiting for the GPU failed with {result}.");
    }
}

/// <summary>
/// Classifies exceptions raised by the Vulkan backend.
/// </summary>
public static class VulkanFault
{
    /// <summary>
    /// Determines whether the exception means that the context can no longer render: the device was
    /// lost, or the GPU stopped completing work.
    /// </summary>
    public static bool IsFatal(Exception exception)
    {
        return exception
            is GpuWaitTimeoutException
                or VkException { Result: VkResult.ErrorDeviceLost };
    }
}
