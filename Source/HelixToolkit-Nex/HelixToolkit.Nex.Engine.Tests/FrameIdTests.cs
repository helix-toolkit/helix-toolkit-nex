using HelixToolkit.Nex.Rendering;
using Microsoft.Extensions.DependencyInjection;
using TextureHandle = HelixToolkit.Nex.Handle<HelixToolkit.Nex.Graphics.Texture>;

namespace HelixToolkit.Nex.Engine.Tests;

/// <summary>
/// All viewports of a display refresh must share one frame of the world, whether the application renders
/// them in one engine frame or a UI host submits each of them separately.
/// </summary>
[TestClass]
public sealed class FrameIdTests
{
    private sealed class ManualTimeProvider : TimeProvider
    {
        private long _ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _ticks;

        public void Advance(double ms) => _ticks += Ms(ms).Ticks;
    }

    private static TimeSpan Ms(double ms) => TimeSpan.FromMilliseconds(ms);

    [TestMethod]
    [DataRow(new[] { 0.0, 0, 16, 16 }, new[] { 1, 1, 2, 2 }, 16, DisplayName = "Two viewports, clock starts at 0")]
    [DataRow(new[] { 10.0, 10, 10, 26, 26 }, new[] { 1, 1, 1, 2, 2 }, 16, DisplayName = "One viewport retries")]
    [DataRow(new[] { 10.0, 26, 10, 42 }, new[] { 1, 2, 2, 3 }, 32, DisplayName = "One viewport renders late")]
    public void CompositionTime_GroupsViewports(double[] times, int[] ids, double elapsedMs)
    {
        var clock = new FrameClock(new ManualTimeProvider());
        for (var i = 0; i < times.Length; ++i)
        {
            clock.Advance(Ms(times[i]));
            Assert.AreEqual((ulong)ids[i], clock.Current.Id, $"Call {i}");
        }
        Assert.AreEqual(Ms(elapsedMs), clock.Current.Time);
    }

    [TestMethod]
    public void RestartedCompositionClock_DoesNotStopTheFrames()
    {
        var time = new ManualTimeProvider();
        var clock = new FrameClock(time);
        clock.Advance(Ms(60_000));
        time.Advance(16);
        clock.Advance(Ms(5));
        Assert.AreEqual(new FrameInfo(2, Ms(16)), clock.Current);
        clock.Advance(Ms(21));
        Assert.AreEqual(new FrameInfo(3, Ms(32)), clock.Current);
    }

    [TestMethod]
    public void CallsWithAndWithoutCompositionTime_CanBeMixed()
    {
        var time = new ManualTimeProvider();
        var clock = new FrameClock(time);
        clock.Advance();
        Assert.AreEqual(new FrameInfo(1, TimeSpan.Zero), clock.Current);
        clock.Advance(); // Always a new frame, even if no time has passed
        Assert.AreEqual(new FrameInfo(2, TimeSpan.Zero), clock.Current);
        time.Advance(10);
        clock.Advance(Ms(500));
        Assert.AreEqual(new FrameInfo(3, Ms(10)), clock.Current);
        time.Advance(10);
        clock.Advance();
        Assert.AreEqual(new FrameInfo(4, Ms(20)), clock.Current);
        clock.Advance(Ms(500)); // Not the same frame, another one has started since
        Assert.AreEqual(5ul, clock.Current.Id);
    }

    [TestMethod]
    public void World_AdvancesOncePerFrame_AndLimitsDeltaTime()
    {
        using var scene = new Scene();
        var world = scene.World;
        Assert.AreEqual(0ul, world.FrameId);

        Update(7, 1000, 1, 0);
        Update(7, 1000, 1, 0);
        Update(8, 1016, 2, 0.016f);
        Update(8, 1016, 2, 0.016f);
        Update(20, 9000, 3, world.MaxDeltaTime); // Was hidden
        Update(21, 9000, 4, 0); // Time stood still

        void Update(ulong id, double ms, ulong frameId, float deltaTime)
        {
            Assert.IsTrue(world.Update(new FrameInfo(id, Ms(ms))));
            Assert.AreEqual(frameId, world.FrameId);
            Assert.AreEqual(deltaTime, world.DeltaTime, 1e-5f);
        }
    }

    [TestMethod]
    public void OneLoop_SharesTheFrame_InAnyViewportOrder()
    {
        using var scene = new Scene();
        // B joins and is drawn first, then only one of them is visible, then a viewport is used once
        RenderFrame(1, scene.A);
        RenderFrame(2, scene.B, scene.A);
        RenderFrame(3, scene.B, scene.A);
        RenderFrame(4, scene.A);
        RenderFrame(5, scene.B);
        RenderFrame(6, scene.A, scene.A);
        using var once = scene.CreateViewport();
        RenderFrame(7, once, scene.A);

        void RenderFrame(ulong frameId, params RenderContext[] viewports)
        {
            scene.Engine.BeginFrame();
            ICommandBuffer? commands = null;
            foreach (var viewport in viewports)
            {
                commands = scene.Engine.RenderOffscreen(viewport, scene.World, TextureHandle.Null, commands);
                Assert.AreEqual(frameId, scene.World.FrameId);
                Assert.AreEqual(scene.Engine.Frame, viewport.Frame);
            }
            scene.Engine.Submit(commands!, TextureHandle.Null);
        }
    }

    [TestMethod]
    public void SeparatelySubmittedViewports_ShareTheFrame()
    {
        using var scene = new Scene();
        Render(scene.A, 0, 1);
        Render(scene.B, 0, 1);
        Render(scene.B, 0, 1);
        Render(scene.B, 16, 2);
        Render(scene.A, 16, 2);
        Render(scene.A, 32, 3); // B renders at half the rate
        Render(scene.A, 48, 4);
        Render(scene.B, 48, 4);
        Assert.AreEqual(8u, scene.Engine.FrameIndex, "The engine still paces every submit.");

        void Render(RenderContext viewport, double ms, ulong frameId)
        {
            scene.Engine.BeginFrame(Ms(ms));
            var commands = scene.Engine.RenderOffscreen(viewport, scene.World, TextureHandle.Null);
            scene.Engine.Submit(commands, TextureHandle.Null);
            Assert.AreEqual(frameId, scene.World.FrameId);
        }
    }

    [TestMethod]
    public void ViewportWithoutSize_DoesNotAdvanceTheWorld()
    {
        using var scene = new Scene();
        scene.A.WindowSize = new Maths.Size(0, 0);
        scene.Engine.BeginFrame();
        scene.Engine.Submit(
            scene.Engine.RenderOffscreen(scene.A, scene.World, TextureHandle.Null),
            TextureHandle.Null
        );
        Assert.AreEqual(0ul, scene.World.FrameId);
    }

    /// <summary>A world with two viewports on the mock backend.</summary>
    private sealed class Scene : IDisposable
    {
        private readonly MockContext _context = new();
        private readonly ServiceProvider _services;

        public Engine Engine { get; }
        public WorldDataProvider World { get; }
        public RenderContext A { get; }
        public RenderContext B { get; }

        public Scene()
        {
            _context.Initialize();
            _services = new ServiceCollection()
                .AddSingleton<IContext>(_context)
                .AddSingleton<IResourceManager, ResourceManager>()
                .BuildServiceProvider();
            Engine = new Engine(new EngineConfig(_services));
            World = new WorldDataProvider(_services);
            Assert.AreEqual(ResultCode.Ok, World.ResourceManager.Initialize());
            Assert.IsTrue(World.Initialize());
            A = CreateViewport();
            B = CreateViewport();
        }

        public RenderContext CreateViewport()
        {
            var viewport = Engine.CreateRenderContext();
            viewport.WindowSize = new Maths.Size(32, 32);
            return viewport;
        }

        public void Dispose()
        {
            A.Dispose();
            B.Dispose();
            World.Dispose();
            _services.Dispose();
            _context.Dispose();
        }
    }
}
