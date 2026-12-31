using System.Runtime.InteropServices;
using TextureHandle = HelixToolkit.Nex.Handle<HelixToolkit.Nex.Graphics.Texture>;

namespace HelixToolkit.Nex.Tests.Vulkan;

/// <summary>
/// Presents to a window that changes without the application recreating the swapchain. Any wrong use of
/// the semaphores of the swapchain ends the test run with a validation error.
/// </summary>
[TestClass]
[TestCategory("GPURequired")]
[TestCategory("HardwareGPURequired")]
public sealed partial class SwapchainRecreationTests
{
    private const int Minimize = 6;
    private const int Restore = 9;

    [TestMethod]
    public void MinimizedWindow_HasNoTexture_AndPresentsAgainOnceRestored()
    {
        using var window = new TestWindow();
        using var context = window.CreateContext();
        Present(context, 5);

        for (var i = 0; i < 3; ++i)
        {
            ShowWindow(window.Handle, Minimize);
            PresentUntil(context, texture => texture.Empty);
            Assert.IsTrue(context.GetCurrentSwapchainTexture().Empty);

            ShowWindow(window.Handle, Restore);
            Present(context, 5);
        }
    }

    [TestMethod]
    public void RecreateSwapchain_WhileMinimized_PresentsAgainOnceRestored()
    {
        using var window = new TestWindow();
        using var context = window.CreateContext();
        Present(context, 5);

        ShowWindow(window.Handle, Minimize);
        context.RecreateSwapchain(320, 240); // A late resize event
        PresentUntil(context, texture => texture.Empty);

        ShowWindow(window.Handle, Restore);
        Present(context, 5);
    }

    [TestMethod]
    public void WindowMinimizedBeforeTheFirstSwapchain_PresentsOnceRestored()
    {
        using var window = new TestWindow();
        ShowWindow(window.Handle, Minimize);
        using var context = window.CreateContext(400, 400);
        Assert.IsTrue(context.GetCurrentSwapchainTexture().Empty);

        ShowWindow(window.Handle, Restore);
        Present(context, 5);
    }

    [TestMethod]
    public void ResizedWindow_GetsATextureOfTheNewSize()
    {
        using var window = new TestWindow();
        using var context = window.CreateContext();
        foreach (var size in new[] { 500, 300, 640, 200 })
        {
            Present(context, 5);
            Assert.IsTrue(SetWindowPos(window.Handle, 0, 0, 0, size, size, 0x16));
            Assert.IsTrue(GetClientRect(window.Handle, out var client));

            PresentUntil(
                context,
                texture =>
                    !texture.Empty
                    && context.GetDimensions(texture) is var dimensions
                    && dimensions.Width == client.Right
                    && dimensions.Height == client.Bottom
            );
        }
        Present(context, 5);
    }

    private static void Present(IContext context, int frames)
    {
        for (var i = 0; i < frames; ++i)
        {
            var texture = context.GetCurrentSwapchainTexture();
            Assert.IsFalse(texture.Empty);
            context.Submit(context.AcquireCommandBuffer(), texture, default);
        }
    }

    /// <summary>
    /// The driver may report a changed window only after another present.
    /// </summary>
    private static void PresentUntil(IContext context, Func<TextureHandle, bool> condition)
    {
        for (var i = 0; i < 10; ++i)
        {
            // Acquired after commands were recorded, like the samples do
            var commands = context.AcquireCommandBuffer();
            var texture = context.GetCurrentSwapchainTexture();
            var reached = condition(texture);
            context.Submit(commands, texture, default);
            if (reached)
            {
                return;
            }
        }
        Assert.Fail("The swapchain did not follow the window.");
    }

    private sealed class TestWindow : IDisposable
    {
        public nint Handle { get; }

        public TestWindow()
        {
            if (!OperatingSystem.IsWindows())
            {
                Assert.Inconclusive("Creates a Win32 window.");
            }
            // WS_OVERLAPPEDWINDOW | WS_VISIBLE
            Handle = CreateWindowExW(0, "STATIC", "Test", 0x10CF0000, 0, 0, 400, 400, 0, 0, 0, 0);
            Assert.AreNotEqual(0, Handle);
        }

        public IContext CreateContext()
        {
            Assert.IsTrue(GetClientRect(Handle, out var client));
            return CreateContext(client.Right, client.Bottom);
        }

        public IContext CreateContext(int width, int height)
        {
            var context = VulkanBuilder.Create(
                new VulkanContextConfig { TerminateOnValidationError = true },
                Handle,
                0
            );
            context.RecreateSwapchain(width, height);
            return context;
        }

        public void Dispose() => DestroyWindow(Handle);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CreateWindowExW(
        uint extendedStyle,
        string className,
        string name,
        uint style,
        int x,
        int y,
        int width,
        int height,
        nint parent,
        nint menu,
        nint instance,
        nint parameter
    );

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyWindow(nint window);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ShowWindow(nint window, int command);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWindowPos(
        nint window,
        nint insertAfter,
        int x,
        int y,
        int width,
        int height,
        uint flags
    );

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetClientRect(nint window, out Rect rect);
}
