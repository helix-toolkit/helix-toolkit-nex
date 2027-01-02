using System.Numerics;
using CncSimulator;
using HelixToolkit.Nex;
using HelixToolkit.Nex.Graphics;
using HelixToolkit.Nex.Graphics.Vulkan;
using HelixToolkit.Nex.Sample.Application;
using ImGuiNET;
using Microsoft.Extensions.Logging;
using SDL3;

// Crater runs on every core by default, which makes some frames late. Its thread pool reads this variable at the
// first cut. On Linux it has to be set before the start, because .NET does not pass changes on to native libraries.
const string CraterThreads = "RAYON_NUM_THREADS";
if (Environment.GetEnvironmentVariable(CraterThreads) is null)
{
    Environment.SetEnvironmentVariable(CraterThreads, Math.Max(1, Environment.ProcessorCount / 2).ToString());
}

using var app = new App(args.FirstOrDefault());
app.Run();

/// <summary>
/// Application host for the CNC simulator. Owns the window, the Vulkan graphics
/// <see cref="IContext"/>, and the SDL-driven application loop. It forwards lifecycle callbacks to the
/// <see cref="CncSimulatorDemo"/> and feeds mouse/keyboard input into ImGui so the in-app viewport and its camera
/// controller can respond to interaction.
/// </summary>
internal sealed class App : Application
{
    public override string Name => "CNC Simulator";

    private static readonly ILogger _logger = LogManager.Create<App>();

    private readonly string? _programPath;
    private IContext? _ctx;
    private CncSimulatorDemo? _demo;

    public App(string? programPath)
        : base(
            new ApplicationConfig()
            {
                WindowResizable = true,
                WindowWidth = 1400,
                WindowHeight = 900,
            }
        )
    {
        _programPath = programPath;
    }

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

        var windowSize = MainWindow.Size;
        _ctx.RecreateSwapchain(windowSize.Width, windowSize.Height);

        _demo = new CncSimulatorDemo(_ctx, _programPath);
        _demo.Initialize(windowSize.Width, windowSize.Height);
    }

    protected override void HandleResize(int width, int height)
    {
        _ctx?.RecreateSwapchain(width, height);
        _demo?.Resize(width, height);
        base.HandleResize(width, height);
    }

    protected override void OnDisplayScaleChanged(float scale)
    {
        if (_demo is { ImGui: { } imGui } && MathF.Abs(scale) > float.Epsilon)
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

    // -----------------------------------------------------------------------
    // ImGui input forwarding (drives the in-app Viewport + camera controller)
    // -----------------------------------------------------------------------

    protected override void OnMouseMove(int x, int y, int xrel, int yrel)
    {
        var imGui = _demo?.ImGui;
        if (imGui != null)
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
        var io = ImGui.GetIO();
        io.AddKeyEvent(SdlScancodeToImGuiKey(scancode), true);
    }

    protected override void OnKeyUp(SDL_Scancode scancode)
    {
        var io = ImGui.GetIO();
        io.AddKeyEvent(SdlScancodeToImGuiKey(scancode), false);
    }

    private static ImGuiKey SdlScancodeToImGuiKey(SDL_Scancode scancode)
    {
        return scancode switch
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
    }

    protected override void OnDisposing()
    {
        _demo?.Dispose();
        _ctx?.Dispose();
        base.OnDisposing();
    }
}
