// See https://aka.ms/new-console-template for more information
using System.Data;
using System.Numerics;
using HelixToolkit.Nex;
using HelixToolkit.Nex.Examples;
using HelixToolkit.Nex.Graphics;
using HelixToolkit.Nex.Graphics.Vulkan;
using HelixToolkit.Nex.Maths;
using HelixToolkit.Nex.Sample.Application;
using Microsoft.Extensions.Logging;
using SDL3;

using var app = new App();
app.Run();

internal class App : Application
{
    public override string Name => "ForwardPlus Test";
    private static readonly ILogger logger = LogManager.Create<App>();
    private IContext? _ctx;
    private LightCullingTest? _example;
    private int _mouseX,
        _mouseY;

    public App()
        : base(new ApplicationConfig() { WindowResizable = true })
    {
        // You can set additional application settings here if needed
    }

    protected override void Initialize()
    {
        base.Initialize();
        // Initialize the application with a specific scene or settings
        // For example, you might want to load a 3D model or set up a camera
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

        _example = new LightCullingTest(_ctx);

        _example.Initialize(windowSize.Width, windowSize.Height);
    }

    protected override void HandleResize(int width, int height)
    {
        _ctx?.RecreateSwapchain(width, height);
        base.HandleResize(width, height);
    }

    protected override void OnDisplayScaleChanged(float scale)
    {
        base.OnDisplayScaleChanged(scale);
    }

    protected override void OnTick()
    {
        _example?.Render(MainWindow.Size.Width, MainWindow.Size.Height);
    }

    protected override void OnMouseMove(int x, int y, int xrel, int yrel)
    {
        _mouseX = x;
        _mouseY = y;
    }

    protected override void OnMouseButtonUp(SDL_Button button)
    {
        if (button == SDL_Button.Left)
        {
            _example?.Pick(_mouseX, _mouseY);
        }
    }

    protected override void OnDisposing()
    {
        _example?.Dispose();
        _ctx?.Dispose();
        base.OnDisposing();
    }
}
