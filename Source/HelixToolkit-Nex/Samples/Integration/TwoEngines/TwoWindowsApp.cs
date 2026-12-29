using System.Diagnostics;
using HelixToolkit.Nex.Graphics;
using HelixToolkit.Nex.Graphics.Vulkan;
using HelixToolkit.Nex.Maths;
using HelixToolkit.Nex.Sample.Application;
using SDL3;
using Vortice.Vulkan;
using static SDL3.SDL3;

namespace TwoEngines;

/// <summary>
/// Shows two windows, each drawn by its own engine, either one after the other on the main thread or on
/// one render thread per engine. Press T to switch.
/// </summary>
internal sealed class TwoWindowsApp : IDisposable
{
    /// <summary>A window and the engine that draws to it.</summary>
    private sealed class Host : IDisposable
    {
        private readonly object _sizeLock = new();
        private Size? _newSize;
        private readonly EngineView _view;
        private long _statisticsStart;
        private int _statisticsFrame;
        private volatile bool _paused;

        public Window Window { get; }
        public string Name { get; }

        /// <summary>The frame rate, written by the thread that renders.</summary>
        public volatile float FramesPerSecond;

        public Host(string name, int variant, int x, int y)
        {
            Name = name;
            Window = new Window(name, 800, 600, WindowFlags.Resizable);
            SDL_SetWindowPosition(Window.Instance, x, y);
            var context = VulkanBuilder.Create(
                new VulkanContextConfig
                {
                    TerminateOnValidationError = true,
                    OnCreateSurface = CreateSurface,
                    ShaderCacheDirectory = Paths.ShaderCacheDir,
                },
                Window.Instance,
                0
            );
            var size = Window.Size;
            context.RecreateSwapchain(size.Width, size.Height);
            _view = new EngineView(context, variant, size, offscreen: false);
            Window.Show();
        }

        private unsafe VkSurfaceKHR CreateSurface(VkInstance instance)
        {
            VkSurfaceKHR surface;
            if (!SDL_Vulkan_CreateSurface(Window.Instance, instance, 0, (ulong**)&surface))
            {
                throw new PlatformNotSupportedException("SDL: Failed to create vulkan surface");
            }
            return surface;
        }

        public void SetPaused(bool paused) => _paused = paused;

        /// <summary>Called on the main thread; the thread that renders applies it.</summary>
        public void SetSize(int width, int height)
        {
            lock (_sizeLock)
            {
                _newSize = new Size(width, height);
            }
        }

        public void RenderFrame()
        {
            if (_paused)
            {
                Thread.Sleep(10);
                return;
            }
            Size? size;
            lock (_sizeLock)
            {
                size = _newSize;
                _newSize = null;
            }
            if (size is { Width: > 0, Height: > 0 } newSize)
            {
                _view.Resize(newSize);
            }
            _view.RenderFrame();

            if (_statisticsStart == 0)
            {
                // The first frame creates pipelines and buffers
                _statisticsStart = Stopwatch.GetTimestamp();
                _statisticsFrame = _view.FrameCount;
                return;
            }
            var elapsed = Stopwatch.GetElapsedTime(_statisticsStart).TotalSeconds;
            if (elapsed >= 0.5)
            {
                FramesPerSecond = (float)((_view.FrameCount - _statisticsFrame) / elapsed);
                _statisticsFrame = _view.FrameCount;
                _statisticsStart = Stopwatch.GetTimestamp();
            }
        }

        public void Dispose()
        {
            _view.Dispose();
            SDL_DestroyWindow(Window.Instance);
        }
    }

    private readonly Host[] _hosts;
    private Thread[] _threads = [];
    private volatile bool _stopThreads;
    private volatile Exception? _threadError;
    private bool _useThreads;

    public TwoWindowsApp(bool useThreads)
    {
        _useThreads = useThreads;
        if (!SDL_Init(SDL_InitFlags.Video) || !SDL_Vulkan_LoadLibrary())
        {
            throw new PlatformNotSupportedException($"SDL is not supported: {SDL_GetError()}");
        }
        // Windows and engines are created one after the other on the main thread
        _hosts = [new Host("Engine A", 0, 60, 120), new Host("Engine B", 1, 900, 120)];
    }

    public unsafe void Run()
    {
        if (_useThreads)
        {
            StartThreads();
        }
        var titleTime = Stopwatch.GetTimestamp();
        while (true)
        {
            // SDL delivers window events only on the main thread
            SDL_Event e;
            while (SDL_PollEvent(&e))
            {
                if (!HandleEvent(e))
                {
                    return;
                }
            }
            if (_threadError is { } error)
            {
                throw new InvalidOperationException("A render thread failed.", error);
            }
            if (_useThreads)
            {
                Thread.Sleep(5);
            }
            else
            {
                foreach (var host in _hosts)
                {
                    host.RenderFrame();
                }
            }
            if (Stopwatch.GetElapsedTime(titleTime).TotalSeconds > 0.5)
            {
                titleTime = Stopwatch.GetTimestamp();
                foreach (var host in _hosts)
                {
                    SDL_SetWindowTitle(
                        host.Window.Instance,
                        $"{host.Name} - {(_useThreads ? "own thread" : "main thread")} - "
                            + $"{host.FramesPerSecond:F0} fps - T: switch threading"
                    );
                }
            }
        }
    }

    /// <returns><see langword="false"/> to quit.</returns>
    private bool HandleEvent(in SDL_Event e)
    {
        switch (e.type)
        {
            case SDL_EventType.Quit:
            case SDL_EventType.WindowCloseRequested:
                return false;
            case SDL_EventType.KeyDown when e.key.scancode == SDL_Scancode.Escape:
                return false;
            case SDL_EventType.KeyDown when e.key.scancode == SDL_Scancode.T && !e.key.repeat:
                if (_useThreads)
                {
                    StopThreads();
                }
                else
                {
                    StartThreads();
                }
                break;
            case SDL_EventType.WindowResized:
                FindHost(e.window.windowID)?.SetSize(e.window.data1, e.window.data2);
                break;
            case SDL_EventType.WindowMinimized:
                FindHost(e.window.windowID)?.SetPaused(true);
                break;
            case SDL_EventType.WindowRestored:
                FindHost(e.window.windowID)?.SetPaused(false);
                break;
        }
        return true;
    }

    private Host? FindHost(SDL_WindowID id) => _hosts.FirstOrDefault(h => h.Window.Id == id);

    private void StartThreads()
    {
        _stopThreads = false;
        _useThreads = true;
        _threads = [.. _hosts.Select(host => new Thread(() => RenderLoop(host)) { Name = host.Name })];
        foreach (var thread in _threads)
        {
            thread.Start();
        }
    }

    private void StopThreads()
    {
        _stopThreads = true;
        foreach (var thread in _threads)
        {
            thread.Join();
        }
        _threads = [];
        _useThreads = false;
    }

    private void RenderLoop(Host host)
    {
        try
        {
            while (!_stopThreads)
            {
                host.RenderFrame();
            }
        }
        catch (Exception error)
        {
            _threadError = error;
        }
    }

    public void Dispose()
    {
        StopThreads();
        foreach (var host in _hosts)
        {
            host.Dispose();
        }
    }
}
