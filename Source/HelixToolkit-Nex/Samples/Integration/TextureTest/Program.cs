using System.Numerics;
using HelixToolkit.Nex;
using HelixToolkit.Nex.Graphics.Vulkan;
using HelixToolkit.Nex.Sample.Application;
using HelixToolkit.Nex.Textures;
using ImGuiNET;
using Microsoft.Extensions.Logging;
using SDL3;
using TextureTest;

// The sample loads JPG and TIFF textures
SkiaSharpCodec.Register();
TiffCodec.Register();

using var app = new App();
app.Run();

internal sealed class App : Application
{
    public override string Name => "Earth Texture Test";

    private static readonly ILogger _logger = LogManager.Create<App>();
    private HelixToolkit.Nex.Graphics.IContext? _ctx;
    private TextureDemo? _demo;

    public App()
        : base(
            new ApplicationConfig
            {
                WindowResizable = true,
                WindowWidth = 1280,
                WindowHeight = 800,
            }
        )
    { }

    protected override void Initialize()
    {
        base.Initialize();

        _ctx = VulkanBuilder.Create(
            new VulkanContextConfig
            {
                TerminateOnValidationError = true,
                OnCreateSurface = CreateSurface,
                ShaderCacheDirectory = Paths.ShaderCacheDir,
            },
            MainWindow.Instance,
            0
        );

        var size = MainWindow.Size;
        _ctx.RecreateSwapchain(size.Width, size.Height);

        _demo = new TextureDemo(_ctx);
        _demo.Initialize(size.Width, size.Height);
    }

    protected override void HandleResize(int width, int height)
    {
        _ctx?.RecreateSwapchain(width, height);
        base.HandleResize(width, height);
    }

    protected override void OnDisplayScaleChanged(float scale)
    {
        if (_demo?.ImGui != null && scale != 0)
            _demo.ImGui.DisplayScale = scale;
        base.OnDisplayScaleChanged(scale);
    }

    protected override void OnTick()
    {
        var io = ImGui.GetIO();
        io.DisplaySize = new Vector2(MainWindow.Size.Width, MainWindow.Size.Height);
        _demo?.Render(MainWindow.Size.Width, MainWindow.Size.Height);
    }

    protected override void OnMouseMove(int x, int y, int xrel, int yrel)
    {
        if (_demo?.ImGui != null)
        {
            var io = ImGui.GetIO();
            io.AddMousePosEvent(x / _demo.ImGui.DisplayScale, y / _demo.ImGui.DisplayScale);
        }
    }

    protected override void OnMouseButtonDown(SDL_Button button)
    {
        base.OnMouseButtonDown(button);
        var io = ImGui.GetIO();
        switch (button)
        {
            case SDL_Button.Left:
                io.AddMouseButtonEvent(0, true);
                break;
            case SDL_Button.Right:
                io.AddMouseButtonEvent(1, true);
                break;
            case SDL_Button.Middle:
                io.AddMouseButtonEvent(2, true);
                break;
        }
    }

    protected override void OnMouseButtonUp(SDL_Button button)
    {
        var io = ImGui.GetIO();
        switch (button)
        {
            case SDL_Button.Left:
                io.AddMouseButtonEvent(0, false);
                break;
            case SDL_Button.Right:
                io.AddMouseButtonEvent(1, false);
                break;
            case SDL_Button.Middle:
                io.AddMouseButtonEvent(2, false);
                break;
        }
    }

    protected override void OnMouseWheel(int deltaX, int deltaY)
    {
        var io = ImGui.GetIO();
        io.AddMouseWheelEvent(deltaX, deltaY);
    }

    protected override void OnKeyDown(SDL_Scancode scancode, bool repeat)
    {
        var io = ImGui.GetIO();
        io.AddKeyEvent(SdlScancodeToImGuiKey(scancode), true);
    }

    protected override void OnKeyUp(SDL_Scancode scancode)
    {
        var io = ImGui.GetIO();
        io.AddKeyEvent(SdlScancodeToImGuiKey(scancode), false);
    }

    private static ImGuiKey SdlScancodeToImGuiKey(SDL_Scancode scancode) =>
        scancode switch
        {
            SDL_Scancode.W => ImGuiKey.W,
            SDL_Scancode.A => ImGuiKey.A,
            SDL_Scancode.S => ImGuiKey.S,
            SDL_Scancode.D => ImGuiKey.D,
            SDL_Scancode.Space => ImGuiKey.Space,
            SDL_Scancode.LeftControl => ImGuiKey.LeftCtrl,
            SDL_Scancode.RightControl => ImGuiKey.RightCtrl,
            SDL_Scancode.LeftShift => ImGuiKey.LeftShift,
            SDL_Scancode.RightShift => ImGuiKey.RightShift,
            SDL_Scancode.Escape => ImGuiKey.Escape,
            SDL_Scancode.Tab => ImGuiKey.Tab,
            SDL_Scancode.Return => ImGuiKey.Enter,
            SDL_Scancode.Backspace => ImGuiKey.Backspace,
            SDL_Scancode.Delete => ImGuiKey.Delete,
            SDL_Scancode.Left => ImGuiKey.LeftArrow,
            SDL_Scancode.Right => ImGuiKey.RightArrow,
            SDL_Scancode.Up => ImGuiKey.UpArrow,
            SDL_Scancode.Down => ImGuiKey.DownArrow,
            _ => ImGuiKey.None,
        };

    protected override void OnDisposing()
    {
        _demo?.Dispose();
        _ctx?.Dispose();
        base.OnDisposing();
    }
}
