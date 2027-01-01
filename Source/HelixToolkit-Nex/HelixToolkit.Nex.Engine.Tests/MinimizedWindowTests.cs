using HelixToolkit.Nex.Rendering;
using Microsoft.Extensions.DependencyInjection;
using TextureHandle = HelixToolkit.Nex.Handle<HelixToolkit.Nex.Graphics.Texture>;

namespace HelixToolkit.Nex.Engine.Tests;

/// <summary>
/// There is no swapchain texture to render to while the window is minimized.
/// </summary>
[TestClass]
public sealed class MinimizedWindowTests
{
    [TestMethod]
    public void Render_SkipsTheFrame_WithoutSwapchainTexture()
    {
        using var context = new MockContext();
        context.Initialize();
        using var services = new ServiceCollection()
            .AddSingleton<IContext>(context)
            .AddSingleton<IResourceManager, ResourceManager>()
            .BuildServiceProvider();
        var engine = new Engine(new EngineConfig(services));
        using var renderContext = engine.CreateRenderContext();
        renderContext.WindowSize = new Maths.Size(32, 32);
        var texture = context.CurrentSwapchainTexture;
        Assert.IsFalse(texture.Empty);
        var acquired = context.AcquiredCommandBuffers.Count;
        var submitted = context.SubmittedCommands.Count;

        context.CurrentSwapchainTexture = TextureHandle.Null;
        for (var i = 0; i < 2 * GraphicsSettings.MaxFrameInFlight; ++i)
        {
            engine.BeginFrame();
            engine.Render(renderContext, null!);
        }
        Assert.AreEqual(acquired, context.AcquiredCommandBuffers.Count);
        Assert.AreEqual(submitted, context.SubmittedCommands.Count);

        context.CurrentSwapchainTexture = texture; // Restored
        engine.BeginFrame();
        engine.Render(renderContext, null!);
        Assert.AreEqual(submitted + 1, context.SubmittedCommands.Count);
        Assert.AreEqual(texture, context.SubmittedCommands[submitted].Item3);
    }

    [TestMethod]
    public void RenderOffscreen_RecordsNothing_WhileTheDataCannotBeUpdated()
    {
        using var context = new MockContext();
        context.Initialize();
        using var services = new ServiceCollection()
            .AddSingleton<IContext>(context)
            .AddSingleton<IResourceManager, ResourceManager>()
            .BuildServiceProvider();
        var engine = new Engine(new EngineConfig(services));
        using var renderContext = engine.CreateRenderContext();
        renderContext.WindowSize = new Maths.Size(32, 32);
        using var world = new WorldDataProvider(services);
        Assert.IsTrue(world.Initialize());

        // The mesh infos have no buffer yet
        Assert.AreEqual(0, Render());
        Assert.AreEqual(ResultCode.Ok, world.ResourceManager.Initialize());
        Assert.AreNotEqual(0, Render());

        int Render()
        {
            engine.BeginFrame();
            var commands = engine.RenderOffscreen(renderContext, world, context.CurrentSwapchainTexture);
            var count = ((MockCommandBuffer)commands).RecordedCommands.Count;
            engine.Submit(commands, TextureHandle.Null);
            return count;
        }
    }
}
