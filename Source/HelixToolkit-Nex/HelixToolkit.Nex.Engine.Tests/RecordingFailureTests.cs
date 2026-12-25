using System.Reflection;
using HelixToolkit.Nex.Rendering;
using Microsoft.Extensions.DependencyInjection;
using TextureHandle = HelixToolkit.Nex.Handle<HelixToolkit.Nex.Graphics.Texture>;

namespace HelixToolkit.Nex.Engine.Tests;

/// <summary>
/// An exception while a frame is recorded must not leave a command buffer open, since that blocks every
/// other thread that needs one.
/// </summary>
[TestClass]
public sealed class RecordingFailureTests
{
    /// <summary>Scene data whose every member throws.</summary>
    public class FailingData : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? method, object?[]? args) =>
            throw new InvalidOperationException("Simulated failure.");
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void RenderOffscreen_DiscardsTheCommandBuffer_WhenRecordingThrows(bool ownCommandBuffer)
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
        var data = DispatchProxy.Create<IRenderDataProvider, FailingData>();
        var commandBuffer = ownCommandBuffer ? context.AcquireCommandBuffer() : null;

        Assert.ThrowsException<InvalidOperationException>(() =>
            engine.RenderOffscreen(renderContext, data, TextureHandle.Null, commandBuffer)
        );

        Assert.IsTrue(context.AcquiredCommandBuffers.Count > 0);
        foreach (var acquired in context.AcquiredCommandBuffers)
        {
            Assert.IsTrue(((MockCommandBuffer)acquired).IsDiscarded);
        }
    }

    [TestMethod]
    public void RenderOffscreen_DiscardsTheCommandBuffer_WhenTheTargetIsMissing()
    {
        using var context = new MockContext();
        context.Initialize();
        using var services = new ServiceCollection()
            .AddSingleton<IContext>(context)
            .AddSingleton<IResourceManager, ResourceManager>()
            .BuildServiceProvider();
        var engine = new Engine(new EngineConfig(services));
        using var renderContext = engine.CreateRenderContext();
        var commandBuffer = context.AcquireCommandBuffer();

        Assert.ThrowsException<InvalidOperationException>(() =>
            engine.RenderOffscreen(renderContext, null!, "Missing", commandBuffer)
        );

        Assert.IsTrue(((MockCommandBuffer)commandBuffer).IsDiscarded);
    }

    [TestMethod]
    [DataRow(true, DisplayName = "Another viewport fails")]
    [DataRow(false, DisplayName = "The caller discards the frame")]
    public void PickingOfADiscardedFrame_IsNotAnsweredWithDataOfTheNextOne(bool recordingFails)
    {
        using var context = new MockContext();
        context.Initialize();
        using var services = new ServiceCollection()
            .AddSingleton<IContext>(context)
            .AddSingleton<IResourceManager, ResourceManager>()
            .BuildServiceProvider();
        var engine = new Engine(new EngineConfig(services));
        using var viewport = engine.CreateRenderContext();
        using var otherViewport = engine.CreateRenderContext();
        viewport.WindowSize = otherViewport.WindowSize = new Maths.Size(64, 64);
        engine.RenderOffscreen(viewport, null!, TextureHandle.Null); // Creates the resources
        viewport.ResourceSet.Textures[SystemBufferNames.TextureEntityId] = (
            (IContext)context
        ).CreateTexture2D(
            Format.RG_F32,
            width: 64,
            height: 64,
            usage: TextureUsageBits.Attachment | TextureUsageBits.Sampled,
            storage: StorageType.Device,
            debugName: SystemBufferNames.TextureEntityId
        );
        var answered = new List<uint>();
        uint Pick() =>
            engine.CreatePickingRequest(viewport, new Vector2(5, 7), r => answered.Add(r.RequestId));

        engine.BeginFrame();
        Pick();
        var discarded = engine.RenderOffscreen(viewport, null!, TextureHandle.Null);
        if (recordingFails)
        {
            var data = DispatchProxy.Create<IRenderDataProvider, FailingData>();
            Assert.ThrowsException<InvalidOperationException>(() =>
                engine.RenderOffscreen(otherViewport, data, TextureHandle.Null, discarded)
            );
        }
        else
        {
            context.Discard(discarded);
        }

        engine.BeginFrame();
        var second = Pick();
        engine.Submit(
            engine.RenderOffscreen(viewport, null!, TextureHandle.Null),
            TextureHandle.Null
        );
        engine.BeginFrame();

        CollectionAssert.AreEqual(new[] { second }, answered);
    }
}
