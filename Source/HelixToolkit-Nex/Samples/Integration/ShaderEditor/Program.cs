using System.Numerics;
using HelixToolkit.Nex;
using HelixToolkit.Nex.Graphics;
using HelixToolkit.Nex.Graphics.Vulkan;
using HelixToolkit.Nex.Sample.Application;
using ImGuiNET;
using SDL3;
using ShaderEditor;

// Set before anything is logged, because loggers are created once
var log = new ErrorLog();
LogManager.Factory = log;

// Optional argument: the directory with the shaders. By default, the sources in the repository are used.
using var app = new App(log, args.FirstOrDefault());
app.Run();

internal sealed class App : Application
{
    public override string Name => "Shader Editor";
    private readonly ErrorLog _log;
    private readonly string? _shaderDirectory;
    private IContext? _ctx;
    private ShaderEditorDemo? _demo;

    public App(ErrorLog log, string? shaderDirectory)
        : base(
            new ApplicationConfig()
            {
                WindowResizable = true,
                WindowWidth = 1600,
                WindowHeight = 900,
            }
        )
    {
        _log = log;
        _shaderDirectory = shaderDirectory;
    }

    protected override void Initialize()
    {
        base.Initialize();
        _ctx = VulkanBuilder.Create(
            new VulkanContextConfig
            {
                // A shader that is being edited may be invalid without failing to compile
                TerminateOnValidationError = false,
                OnCreateSurface = CreateSurface,
                ShaderCacheDirectory = Paths.ShaderCacheDir,
            },
            MainWindow.Instance,
            0
        );
        var windowSize = MainWindow.Size;
        _ctx.RecreateSwapchain(windowSize.Width, windowSize.Height);

        _demo = new ShaderEditorDemo(_ctx, _log, _shaderDirectory);
        _demo.Initialize();
        _demo.CloseConfirmed += Close;
        _ = SDL3.SDL3.SDL_StartTextInput(MainWindow.Instance);
    }

    protected override void HandleResize(int width, int height)
    {
        _ctx?.RecreateSwapchain(width, height);
        base.HandleResize(width, height);
    }

    protected override void OnDisplayScaleChanged(float scale)
    {
        if (_demo?.ImGui is { } imGui && scale > 0)
        {
            imGui.DisplayScale = scale;
        }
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
        if (_demo?.ImGui is { } imGui)
        {
            var io = ImGui.GetIO();
            io.AddMousePosEvent(x / imGui.DisplayScale, y / imGui.DisplayScale);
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
        AddKeyEvent(scancode, true);
    }

    protected override void OnKeyUp(SDL_Scancode scancode)
    {
        AddKeyEvent(scancode, false);
    }

    protected override void OnTextInput(string text)
    {
        ImGui.GetIO().AddInputCharactersUTF8(text);
    }

    private static void AddKeyEvent(SDL_Scancode scancode, bool down)
    {
        var io = ImGui.GetIO();
        var key = SdlScancodeToImGuiKey(scancode);
        if (key is ImGuiKey.LeftCtrl or ImGuiKey.RightCtrl)
        {
            io.AddKeyEvent(ImGuiKey.ModCtrl, down);
        }
        else if (key is ImGuiKey.LeftShift or ImGuiKey.RightShift)
        {
            io.AddKeyEvent(ImGuiKey.ModShift, down);
        }
        io.AddKeyEvent(key, down);
    }

    private static ImGuiKey SdlScancodeToImGuiKey(SDL_Scancode scancode)
    {
        return scancode switch
        {
            // The keys with a shortcut in text boxes. Characters arrive in OnTextInput. Escape is left out,
            // because it drops all edits since the text box got the focus.
            SDL_Scancode.A => ImGuiKey.A,
            SDL_Scancode.C => ImGuiKey.C,
            SDL_Scancode.S => ImGuiKey.S,
            SDL_Scancode.V => ImGuiKey.V,
            SDL_Scancode.X => ImGuiKey.X,
            SDL_Scancode.Y => ImGuiKey.Y,
            SDL_Scancode.Z => ImGuiKey.Z,
            SDL_Scancode.Space => ImGuiKey.Space,
            SDL_Scancode.LeftControl => ImGuiKey.LeftCtrl,
            SDL_Scancode.RightControl => ImGuiKey.RightCtrl,
            SDL_Scancode.LeftShift => ImGuiKey.LeftShift,
            SDL_Scancode.RightShift => ImGuiKey.RightShift,
            SDL_Scancode.Tab => ImGuiKey.Tab,
            SDL_Scancode.Return => ImGuiKey.Enter,
            SDL_Scancode.Backspace => ImGuiKey.Backspace,
            SDL_Scancode.Delete => ImGuiKey.Delete,
            SDL_Scancode.Left => ImGuiKey.LeftArrow,
            SDL_Scancode.Right => ImGuiKey.RightArrow,
            SDL_Scancode.Up => ImGuiKey.UpArrow,
            SDL_Scancode.Down => ImGuiKey.DownArrow,
            SDL_Scancode.Home => ImGuiKey.Home,
            SDL_Scancode.End => ImGuiKey.End,
            SDL_Scancode.PageUp => ImGuiKey.PageUp,
            SDL_Scancode.PageDown => ImGuiKey.PageDown,
            _ => ImGuiKey.None,
        };
    }

    protected override bool OnClosing()
    {
        if (_demo is null)
        {
            return true;
        }
        _demo.RequestClose();
        _ = SDL3.SDL3.SDL_RestoreWindow(MainWindow.Instance); // Nothing is drawn while it is minimized
        return false;
    }

    protected override void OnDisposing()
    {
        _demo?.Dispose();
        _ctx?.Dispose();
        base.OnDisposing();
    }
}
