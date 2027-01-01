using System.Numerics;
using HelixToolkit.Nex.Graphics.Mock;
using HelixToolkit.Nex.Rendering;
using ImGuiNET;
using Microsoft.Extensions.DependencyInjection;
using Gui = ImGuiNET.ImGui;
using ImGuiViewport = HelixToolkit.Nex.ImGui.Viewport;

namespace HelixToolkit.Nex.Engine.Tests;

[TestClass]
[DoNotParallelize] // ImGui has one current context per process
public sealed class ImGuiViewportPointerTests
{
    private static readonly Vector2 _size = new(100, 80);

    [TestMethod]
    public unsafe void OnlyTheHoveredViewport_HasAPointer()
    {
        using var context = new MockContext();
        context.Initialize();
        using var services = new ServiceCollection().AddSingleton<IContext>(context).BuildServiceProvider();
        using var left = new RenderContext(services);
        using var right = new RenderContext(services);
        using var texture = ((IContext)context).CreateTexture2D(
            Format.RGBA_UN8,
            width: 100,
            height: 80,
            usage: TextureUsageBits.Attachment | TextureUsageBits.Sampled,
            storage: StorageType.Device,
            debugName: "Viewport"
        );
        var leftViewport = new ImGuiViewport(left) { WindowId = "Left" };
        var rightViewport = new ImGuiViewport(right) { WindowId = "Right" };

        var gui = Gui.CreateContext();
        Gui.SetCurrentContext(gui);
        try
        {
            var io = Gui.GetIO();
            io.NativePtr->IniFilename = null; // Write no file
            io.DisplaySize = new Vector2(300, 100);
            io.Fonts.GetTexDataAsRGBA32(out byte* _, out _, out _);

            Move(new Vector2(30, 20));
            Assert.AreEqual(new Vector2(30, 20), left.Pointer);
            Assert.IsFalse(right.PointerValid);

            Move(new Vector2(150, 20));
            Assert.IsFalse(left.PointerValid);
            Assert.AreEqual(new Vector2(50, 20), right.Pointer);

            Move(new Vector2(250, 20)); // Next to both
            Assert.IsFalse(left.PointerValid);
            Assert.IsFalse(right.PointerValid);

            leftViewport.ReportPointerToRenderContext = false;
            left.SetPointer(7, 8); // By the application
            Move(new Vector2(150, 20));
            Assert.AreEqual(new Vector2(7, 8), left.Pointer);

            void Move(Vector2 position)
            {
                io.AddMousePosEvent(position.X, position.Y);
                for (var i = 0; i < 3; ++i) // ImGui finds the hovered window with the layout of the last frame
                {
                    Gui.NewFrame();
                    leftViewport.Draw(texture, Vector2.Zero, _size);
                    rightViewport.Draw(texture, new Vector2(100, 0), _size);
                    Gui.EndFrame();
                }
            }
        }
        finally
        {
            Gui.DestroyContext(gui);
        }
    }
}
