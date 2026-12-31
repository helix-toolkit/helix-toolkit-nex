namespace HelixToolkit.Nex.Tests.Vulkan;

/// <summary>
/// Unit tests for VulkanContextConfig default field values.
/// Validates: Requirements 3.1, 3.3
/// </summary>
[TestClass]
public class VulkanContextConfigDefaultsTests
{
    /// <summary>
    /// EnableExternalMemoryWin32 defaults to false, ensuring the extension
    /// is not loaded unless explicitly opted in.
    /// Validates: Requirements 3.1, 3.3
    /// </summary>
    [TestMethod]
    public void EnableExternalMemoryWin32_DefaultsToFalse()
    {
        var config = new VulkanContextConfig();
        Assert.IsFalse(config.EnableExternalMemoryWin32);
    }

    /// <summary>
    /// EnableExternalMemoryFd defaults to false, ensuring the Linux external-memory-fd
    /// extensions are not loaded unless explicitly opted in.
    /// Validates: Requirements 6.1, 6.4
    /// </summary>
    [TestMethod]
    public void EnableExternalMemoryFd_DefaultsToFalse()
    {
        var config = new VulkanContextConfig();
        Assert.IsFalse(config.EnableExternalMemoryFd);
    }

    /// <summary>
    /// RequiredDeviceLuid defaults to null, meaning no LUID filtering
    /// is applied during physical device selection.
    /// Validates: Requirements 3.1, 3.3
    /// </summary>
    [TestMethod]
    public void RequiredDeviceLuid_DefaultsToNull()
    {
        var config = new VulkanContextConfig();
        Assert.IsNull(config.RequiredDeviceLuid);
    }

    /// <summary>
    /// ShaderCacheDirectory defaults to null, so that nothing is written to disk unless
    /// explicitly opted in.
    /// </summary>
    [TestMethod]
    public void ShaderCacheDirectory_DefaultsToNull()
    {
        var config = new VulkanContextConfig();
        Assert.IsNull(config.ShaderCacheDirectory);
    }
}
