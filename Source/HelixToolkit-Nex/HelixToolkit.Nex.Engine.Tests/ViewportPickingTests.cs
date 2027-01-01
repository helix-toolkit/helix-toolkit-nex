using System.Collections;
using System.Numerics;
using System.Reflection;
using System.Runtime.InteropServices;
using HelixToolkit.Nex.ECS;
using HelixToolkit.Nex.Graphics.Mock;
using HelixToolkit.Nex.Rendering;
using HelixToolkit.Nex.Rendering.Components;
using HelixToolkit.Nex.Rendering.Gizmos;
using Microsoft.Extensions.DependencyInjection;
using TextureHandle = HelixToolkit.Nex.Handle<HelixToolkit.Nex.Graphics.Texture>;

namespace HelixToolkit.Nex.Engine.Tests;

/// <summary>Picking requests of several viewports, and those that never get a result.</summary>
[TestClass]
public sealed class ViewportPickingTests
{
    /// <summary>Returns the buffer offset of each copied pixel, or a fixed value.</summary>
    private sealed class ReadbackContext : MockContext
    {
        public Func<BufferHandle, uint, ulong> Read { get; set; } = (_, offset) => offset;

        public override ResultCode GetBufferSubData(in BufferHandle handle, uint offset, uint size, nint data)
        {
            Marshal.WriteInt64(data, unchecked((long)Read(handle, offset)));
            return ResultCode.Ok;
        }
    }

    private sealed class Scene : IDisposable
    {
        private readonly ServiceProvider _services;

        public ReadbackContext Context { get; } = new();
        public Engine Engine { get; }
        public int PendingCount => ((ICollection)GetField(Engine, "_pendingPickings")).Count;

        public Scene()
        {
            Context.Initialize();
            _services = new ServiceCollection()
                .AddSingleton<IContext>(Context)
                .AddSingleton<IResourceManager, ResourceManager>()
                .BuildServiceProvider();
            Engine = new Engine(new EngineConfig(_services));
        }

        public WorldDataProvider CreateWorldThatCannotBeUpdated()
        {
            var world = new WorldDataProvider(_services); // The resource manager is not initialized
            Assert.IsTrue(world.Initialize());
            return world;
        }

        public RenderContext AddViewport()
        {
            var viewport = Engine.CreateRenderContext();
            viewport.WindowSize = new Maths.Size(64, 64);
            Engine.RenderOffscreen(viewport, null!, TextureHandle.Null); // Creates its textures
            viewport.ResourceSet.Textures[SystemBufferNames.TextureEntityId] = ((IContext)Context).CreateTexture2D(
                Format.RG_F32,
                width: 64,
                height: 64,
                usage: TextureUsageBits.Attachment | TextureUsageBits.Sampled,
                storage: StorageType.Device,
                debugName: SystemBufferNames.TextureEntityId
            );
            return viewport;
        }

        public void Frame(params (RenderContext Viewport, WorldDataProvider? World)[] viewports)
        {
            ICommandBuffer? commands = null;
            foreach (var (viewport, world) in viewports)
            {
                commands = Engine.RenderOffscreen(viewport, world!, TextureHandle.Null, commands);
            }
            Engine.Submit(commands!, TextureHandle.Null);
            Engine.BeginFrame();
        }

        public void Dispose()
        {
            _services.Dispose();
            Context.Dispose();
        }
    }

    private static object GetField(object owner, string name) =>
        owner.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(owner)!;

    [TestMethod]
    public void RequestFromACallback_IsDelivered()
    {
        using var scene = new Scene();
        using var a = scene.AddViewport();
        using var b = scene.AddViewport();
        var log = new List<string>();
        scene.Engine.BeginFrame();
        scene.Engine.CreatePickingRequest(
            a,
            new Vector2(1, 1),
            _ =>
            {
                log.Add("a");
                scene.Engine.CreatePickingRequest(a, new Vector2(2, 2), _ => log.Add("a2"));
            }
        );
        scene.Engine.CreatePickingRequest(b, new Vector2(1, 1), _ => log.Add("b"));

        scene.Frame((a, null), (b, null));
        CollectionAssert.AreEquivalent(new[] { "a", "b" }, log);
        scene.Frame((a, null), (b, null));
        Assert.AreEqual(3, log.Count);
        Assert.AreEqual("a2", log[2]);
        Assert.AreEqual(0, scene.PendingCount);
    }

    [TestMethod]
    public void RequestThatCannotBeCopied_IsForgotten()
    {
        using var scene = new Scene();
        using var viewport = scene.AddViewport();
        var delivered = 0;
        scene.Engine.BeginFrame();

        viewport.WindowSize = new Maths.Size(200, 200); // Larger than the texture
        scene.Engine.CreatePickingRequest(viewport, new Vector2(100, 100), _ => ++delivered);
        scene.Engine.CreatePickingRequest(viewport, new Vector2(1, 1), _ => ++delivered);
        viewport.WindowSize = new Maths.Size(64, 64);
        scene.Frame((viewport, null));
        Assert.AreEqual(1, delivered);
        Assert.AreEqual(0, scene.PendingCount);

        viewport.ResourceSet.Textures[SystemBufferNames.TextureEntityId] = TextureHandle.Null;
        scene.Engine.CreatePickingRequest(viewport, new Vector2(1, 1), _ => ++delivered);
        scene.Frame((viewport, null));
        Assert.AreEqual(1, delivered);
        Assert.AreEqual(0, scene.PendingCount);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void RequestOfADisposedViewport_IsForgotten(bool afterSubmit)
    {
        using var scene = new Scene();
        var disposed = scene.AddViewport();
        using var other = scene.AddViewport();
        var delivered = 0;
        scene.Engine.BeginFrame();
        scene.Engine.CreatePickingRequest(disposed, new Vector2(1, 1), _ => ++delivered);
        if (afterSubmit)
        {
            scene.Engine.Submit(
                scene.Engine.RenderOffscreen(disposed, null!, TextureHandle.Null),
                TextureHandle.Null
            );
            disposed.Dispose();
            scene.Engine.BeginFrame();
        }
        else
        {
            disposed.Dispose();
            scene.Frame((other, null));
        }
        Assert.AreEqual(0, delivered);
        Assert.AreEqual(0, scene.PendingCount);
    }

    [TestMethod]
    public void ViewportRenderedTwicePerFrame_KeepsItsRequestsApart()
    {
        using var scene = new Scene();
        using var viewport = scene.AddViewport();
        var results = new List<ulong>();
        scene.Engine.BeginFrame();
        for (var frame = 0; frame < 2; ++frame)
        {
            results.Clear();
            scene.Engine.CreatePickingRequest(viewport, new Vector2(1, 1), r => results.Add(r.Data));
            var commands = scene.Engine.RenderOffscreen(viewport, null!, TextureHandle.Null);
            scene.Engine.CreatePickingRequest(viewport, new Vector2(2, 2), r => results.Add(r.Data));
            scene.Engine.RenderOffscreen(viewport, null!, TextureHandle.Null, commands);
            scene.Engine.Submit(commands, TextureHandle.Null);
            scene.Engine.BeginFrame();
            CollectionAssert.AreEquivalent(new ulong[] { 0, sizeof(ulong) }, results);
        }
    }

    [TestMethod]
    public void ViewportRenderedTwicePerFrame_CopiesExcessRequestsInTheNextFrame()
    {
        const int Count = (int)GraphicsSettings.MaxRequestsPerFrame;
        using var scene = new Scene();
        using var viewport = scene.AddViewport();
        var requested = new List<uint>();
        var delivered = new List<uint>();
        scene.Engine.BeginFrame();
        Request(Count - 1);
        var commands = scene.Engine.RenderOffscreen(viewport, null!, TextureHandle.Null);
        Request(3);
        scene.Engine.RenderOffscreen(viewport, null!, TextureHandle.Null, commands);
        scene.Engine.Submit(commands, TextureHandle.Null);
        scene.Engine.BeginFrame();
        CollectionAssert.AreEquivalent(requested.Take(Count).ToArray(), delivered);

        Request(1);
        scene.Frame((viewport, null));
        CollectionAssert.AreEquivalent(requested, delivered);
        Assert.AreEqual(0, scene.PendingCount);

        void Request(int count)
        {
            for (var i = 0; i < count; ++i)
            {
                var id = scene.Engine.CreatePickingRequest(
                    viewport,
                    new Vector2(1, 1),
                    r => delivered.Add(r.RequestId)
                );
                Assert.AreNotEqual(RenderContext.InvalidPickingRequestId, id);
                requested.Add(id);
            }
        }
    }

    [TestMethod]
    public void DroppedRequests_DoNotDelayThoseOfTheNextRendering()
    {
        using var scene = new Scene();
        using var viewport = scene.AddViewport();
        var dropped = 0;
        var delivered = 0;
        scene.Engine.BeginFrame();
        viewport.WindowSize = new Maths.Size(200, 200); // Larger than the texture
        for (var i = 0; i < GraphicsSettings.MaxRequestsPerFrame; ++i)
        {
            scene.Engine.CreatePickingRequest(viewport, new Vector2(100, 100), _ => ++dropped);
        }
        var commands = scene.Engine.RenderOffscreen(viewport, null!, TextureHandle.Null);
        scene.Engine.CreatePickingRequest(viewport, new Vector2(1, 1), _ => ++delivered);
        scene.Engine.RenderOffscreen(viewport, null!, TextureHandle.Null, commands);
        scene.Engine.Submit(commands, TextureHandle.Null);
        scene.Engine.BeginFrame();
        Assert.AreEqual(0, dropped);
        Assert.AreEqual(1, delivered);
        Assert.AreEqual(0, scene.PendingCount);
    }

    [TestMethod]
    public void SkippedViewport_DoesNotDropTheRequestsOfAnother()
    {
        using var scene = new Scene();
        using var skipped = scene.AddViewport();
        using var drawn = scene.AddViewport();
        using var world = scene.CreateWorldThatCannotBeUpdated();
        var log = new List<string>();
        scene.Engine.BeginFrame();
        scene.Engine.CreatePickingRequest(skipped, new Vector2(1, 1), _ => log.Add("skipped"));
        scene.Engine.CreatePickingRequest(drawn, new Vector2(1, 1), _ => log.Add("drawn"));
        scene.Frame((drawn, null), (skipped, world));
        CollectionAssert.AreEqual(new[] { "drawn" }, log);
        Assert.AreEqual(0, scene.PendingCount);
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    public void ViewportWithoutPointer_KeepsTheGizmoHighlightOfAnother(int hovered)
    {
        using var scene = new Scene();
        using var world = World.CreateWorld();
        var definition = new GizmoDefinition(
            GizmoMode.Translate,
            GizmoSpace.World,
            new GizmoHandleConfiguration(100f, GizmoOcclusionMode.AlwaysOnTop)
        );
        Assert.IsTrue(scene.Engine.Gizmos.TryCreateGizmo(definition, out var gizmo));
        var entity = world.CreateEntity();
        Assert.IsTrue(scene.Engine.Gizmos.TrySetGizmo(entity, gizmo));
        entity.TryGet(out GizmoDrawInfo info);
        Utils.PackGizmoInfo((uint)entity.Id, info.Handles[0].Id, out var r, out var g);

        using var a = scene.AddViewport();
        using var b = scene.AddViewport();
        var viewport = hovered == 0 ? a : b;
        viewport.SetPointer(5, 5);
        var staging = (BufferResource[])GetField(viewport.PickingContext, "_stagingBuffer");
        scene.Context.Read = (buffer, _) => staging.Any(s => s.Handle == buffer) ? r | ((ulong)g << 32) : 0;

        scene.Engine.BeginFrame();
        for (var frame = 0; frame < 6; ++frame)
        {
            scene.Frame((a, null), (b, null));
            entity.TryGet(out info);
            Assert.IsNotNull(info.HighlightedHandle, $"Frame {frame}");
        }

        // The pointer leaves while a hover pick is in flight
        scene.Engine.Submit(
            scene.Engine.RenderOffscreen(viewport, null!, TextureHandle.Null),
            TextureHandle.Null
        );
        viewport.SetPointer(-1, -1);
        scene.Engine.BeginFrame();
        entity.TryGet(out info);
        Assert.IsNull(info.HighlightedHandle);

        // A viewport that is disposed under the pointer
        viewport.SetPointer(5, 5);
        scene.Frame((a, null), (b, null));
        entity.TryGet(out info);
        Assert.IsNotNull(info.HighlightedHandle);
        viewport.Dispose();
        scene.Engine.BeginFrame();
        entity.TryGet(out info);
        Assert.IsNull(info.HighlightedHandle);
    }
}
