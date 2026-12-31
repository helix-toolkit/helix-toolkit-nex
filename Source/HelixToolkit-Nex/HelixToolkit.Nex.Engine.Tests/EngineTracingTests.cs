using HelixToolkit.Nex.Rendering;
using HelixToolkit.Nex.Trace;
using Microsoft.Extensions.DependencyInjection;
using TextureHandle = HelixToolkit.Nex.Handle<HelixToolkit.Nex.Graphics.Texture>;

namespace HelixToolkit.Nex.Engine.Tests;

[TestClass]
[DoNotParallelize] // Enables tracing for the whole process
public sealed class EngineTracingTests
{
    [TestMethod]
    public void State_IsTracedOnlyWhileTracingIsEnabled()
    {
        using var context = new MockContext();
        context.Initialize();
        using var services = new ServiceCollection()
            .AddSingleton<IContext>(context)
            .AddSingleton<IResourceManager, ResourceManager>()
            .BuildServiceProvider();
        var engine = new Engine(new EngineConfig(services));
        using var world = new WorldDataProvider(services);
        Assert.IsTrue(world.Initialize());
        using var viewport = engine.CreateRenderContext();
        viewport.WindowSize = new Maths.Size(32, 32);
        var name = $"Engine-{engine.Id}";
        var wasEnabled = TracerFactory.GlobalEnabled;
        try
        {
            TracerFactory.Disable();
            RenderFrame(0);
            Assert.IsFalse(TracerFactory.GetAllTracers().ContainsKey(name));

            TracerFactory.Enable(); // After the engine was created
            var tracer = TracerFactory.GetTracer(name);
            RenderFrame(16);
            RenderFrame(16);
            RenderFrame(48);

            CollectionAssert.AreEqual(new double[] { 2, 3, 4 }, Values("FrameIndex"));
            CollectionAssert.AreEqual(new double[] { 2, 2, 3 }, Values("Frame.Id"));
            CollectionAssert.AreEqual(new double[] { 16, 16, 48 }, Values("Frame.Time"));
            CollectionAssert.AreEqual(new double[] { 0, 0, 0 }, Values("PendingPickings"));
            CollectionAssert.AreEqual(new double[] { 0, 0, 0 }, Values("RecordedPickings"));
            CollectionAssert.AreEqual(new double[] { 2, 2, 3 }, Values("World.FrameId"));
            var deltaTimes = Values("World.DeltaTime");
            Assert.AreEqual(3, deltaTimes.Length);
            Assert.AreEqual(16, deltaTimes[0], 1e-3);
            Assert.AreEqual(32, deltaTimes[2], 1e-3);
            foreach (var scope in new[] { "BeginFrame", "RenderOffscreen", "Submit" })
            {
                Assert.AreEqual(3, tracer.GetTraceEntries().Count(e => e.Name == scope), scope);
            }

            TracerFactory.Disable();
            var count = tracer.GetTraceEntries().Count;
            RenderFrame(64);
            Assert.AreEqual(count, tracer.GetTraceEntries().Count);

            double[] Values(string value) =>
                [.. tracer.GetTraceEntries().Where(e => e.Name == value).Select(e => e.Value)];
        }
        finally
        {
            TracerFactory.RemoveTracer(name);
            if (wasEnabled)
            {
                TracerFactory.Enable();
            }
            else
            {
                TracerFactory.Disable();
            }
        }

        void RenderFrame(double ms)
        {
            engine.BeginFrame(TimeSpan.FromMilliseconds(ms));
            engine.Submit(engine.RenderOffscreen(viewport, world, TextureHandle.Null), TextureHandle.Null);
        }
    }
}
