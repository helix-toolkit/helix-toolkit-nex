using HelixToolkit.Nex.Engine.Data;
using HelixToolkit.Nex.Geometries;
using HelixToolkit.Nex.Rendering;
using HelixToolkit.Nex.Rendering.Components;
using HelixToolkit.Nex.Scene;
using HelixToolkit.Nex.Shaders;
using HelixToolkit.Nex.Shaders.Frag;
using Microsoft.Extensions.DependencyInjection;

namespace HelixToolkit.Nex.Engine.Tests;

/// <summary>
/// Every engine owns its geometries and materials. Their changes must reach the engine's own GPU data
/// completely (issue #181) and must not touch another engine in the process (issues #182 and #185).
/// </summary>
[TestClass]
public sealed class EngineResourceIsolationTests
{
    /// <summary>Observes the GPU waits and buffer uploads of one engine.</summary>
    private sealed class ObservedContext : MockContext, IContext
    {
        /// <summary>The shared resource buffers wait for the GPU before each update.</summary>
        public int WaitCount { get; private set; }
        public bool TimeOut { get; set; }
        public Action? OnNextUpload { get; set; }

        void IContext.WaitAll(bool reset)
        {
            ++WaitCount;
            if (TimeOut)
            {
                throw new GpuWaitTimeoutException("Simulated hang.");
            }
            WaitAll(reset);
        }

        ResultCode IContext.Upload(in BufferHandle handle, uint offset, nint data, uint size)
        {
            var action = OnNextUpload;
            OnNextUpload = null;
            action?.Invoke();
            return Upload(handle, offset, data, size);
        }
    }

    /// <summary>The per-engine resources and a scene, without the render graph.</summary>
    private sealed class Host : IDisposable
    {
        private readonly ServiceProvider _services;
        public ObservedContext Context { get; } = new();
        public ResourceManager Resources { get; }
        public WorldDataProvider Scene { get; }

        public Host()
        {
            Assert.AreEqual(ResultCode.Ok, Context.Initialize());
            var services = new ServiceCollection();
            services.AddSingleton<IContext>(Context);
            services.AddSingleton<IResourceManager, ResourceManager>();
            _services = services.BuildServiceProvider();
            Resources = (ResourceManager)_services.GetRequiredService<IResourceManager>();
            Assert.AreEqual(ResultCode.Ok, Resources.Initialize());
            Scene = new WorldDataProvider(_services);
            Assert.IsTrue(Scene.Initialize());
        }

        public Geometry AddGeometry(int indexCount)
        {
            var geometry = new Geometry(
                [new Vector4(0, 0, 0, 1), new Vector4(1, 0, 0, 1), new Vector4(0, 1, 0, 1)],
                Enumerable.Range(0, indexCount).Select(i => (uint)(i % 3))
            );
            Assert.IsTrue(Resources.Geometries.Add(geometry).Valid);
            return geometry;
        }

        public MeshNode AddMesh(Geometry geometry, PBRMaterialProperties material) =>
            new(Scene.World, "Mesh") { Geometry = geometry, MaterialProperties = material };

        public PBRMaterialProperties AddMaterial() =>
            Resources.PBRPropertyManager.Create("PBR");

        public void Frame()
        {
            Resources.ProcessEvents();
            Assert.IsTrue(Scene.Update(default));
        }

        public IDrawStream<MeshDraw> GetStream(Node node)
        {
            foreach (var stream in Scene.MeshDrawStreams.AllStreams)
            {
                if (stream.GetDraw(node.Entity).SlotIndex >= 0)
                {
                    return stream;
                }
            }
            throw new AssertFailedException("The mesh is not drawn.");
        }

        public MeshDraw GetDraw(Node node)
        {
            foreach (var stream in Scene.MeshDrawStreams.AllStreams)
            {
                var (draw, index) = stream.GetDraw(node.Entity);
                if (index >= 0)
                {
                    return draw;
                }
            }
            Assert.Fail("The mesh is not drawn.");
            return default;
        }

        public void Dispose()
        {
            Scene.Dispose();
            Resources.Dispose();
            _services.Dispose();
            Context.Dispose();
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)] // Static geometry in a dynamic stream
    public void ReusingAGeometrySlot_MovesTheIndicesOfUntouchedDraws(bool dynamicInstancing)
    {
        using var host = new Host();
        var material = host.AddMaterial();
        var removed = host.AddGeometry(6);
        var kept = host.AddGeometry(3);
        var keptMesh = host.AddMesh(kept, material);
        if (dynamicInstancing)
        {
            var instancing = new Instancing(true) { Transforms = [Instancing.Identity] };
            Assert.IsTrue(host.Resources.InstancingManager.Add(instancing));
            keptMesh.Instancing = instancing;
        }
        host.Frame();
        Assert.AreEqual(6u, host.GetDraw(keptMesh).FirstIndex);

        // The new geometry takes the first pool slot, so the kept one moves behind it. No entity
        // changes: adding a mesh would rebuild the stream anyway and hide a stale offset.
        Assert.IsTrue(host.Resources.Geometries.Remove(removed));
        var added = host.AddGeometry(12);
        host.Frame();

        Assert.AreEqual(12u, kept.IndexOffset);
        Assert.AreEqual(12u, host.GetDraw(keptMesh).FirstIndex, "The draw kept a stale offset.");
        Assert.AreEqual(0u, added.IndexOffset);
    }

    [TestMethod]
    public void GeometryChanges_DoNotRebuildAnotherEngine()
    {
        using var a = new Host();
        using var b = new Host();
        b.AddGeometry(3);
        b.Frame();
        a.Frame();
        var versionA = a.Resources.StaticMeshIndexData.LayoutVersion;
        var versionB = b.Resources.StaticMeshIndexData.LayoutVersion;
        b.Frame();
        var waits = b.Context.WaitCount;

        a.AddGeometry(3);
        b.Frame();
        Assert.AreEqual(waits, b.Context.WaitCount, "The other engine updated its buffers.");
        a.Frame();

        Assert.AreEqual(versionB, b.Resources.StaticMeshIndexData.LayoutVersion);
        Assert.AreNotEqual(
            versionA,
            a.Resources.StaticMeshIndexData.LayoutVersion,
            "The owner did not update."
        );
    }

    [TestMethod]
    public void MaterialChanges_DoNotReachAnotherEngine()
    {
        using var a = new Host();
        using var b = new Host();
        var materials = Enumerable.Range(0, 5).Select(_ => a.AddMaterial()).ToArray();
        b.AddMaterial();
        a.Frame();
        b.Frame();
        b.Frame();
        a.Frame();
        var waitsA = a.Context.WaitCount;
        var waitsB = b.Context.WaitCount;

        materials[4].Metallic = 0.25f; // Past the end of the other pool
        materials[0].Metallic = 0.5f; // The slot of the other engine's material
        b.Frame();
        a.Frame();

        Assert.AreEqual(waitsB, b.Context.WaitCount, "The other engine updated its buffers.");
        Assert.AreEqual(waitsA + 1, a.Context.WaitCount, "The owner did not update its buffer.");

        Assert.AreEqual(5u, a.Resources.PBRPropertyData.Count);
        Assert.AreEqual(1u, b.Resources.PBRPropertyData.Count);
    }

    [TestMethod]
    public void MaterialTypeChange_RebuildsOnlyTheOwnersDraws()
    {
        using var a = new Host();
        using var b = new Host();
        var material = a.AddMaterial();
        var meshA = a.AddMesh(a.AddGeometry(3), material);
        var meshB = b.AddMesh(b.AddGeometry(3), b.AddMaterial());
        a.Frame();
        b.Frame();
        a.Frame();
        b.Frame();
        var streamB = b.GetStream(meshB);
        var bufferB = streamB.Buffer;

        material.MaterialTypeName = nameof(PBRShadingMode.Unlit);
        b.Frame();
        a.Frame();

        Assert.AreEqual(bufferB, streamB.Buffer, "The other engine uploaded its draws again.");
        Assert.AreEqual((uint)PBRShadingMode.Unlit, a.GetDraw(meshA).MaterialType);
    }

    [TestMethod]
    public void InstancingChange_RebuildsOnlyTheOwnersDraws()
    {
        using var a = new Host();
        using var b = new Host();
        var instancings = new List<Instancing>();
        var meshes = new List<MeshNode>();
        foreach (var host in new[] { a, b })
        {
            var instancing = new Instancing(false) { Transforms = [Instancing.Identity] };
            Assert.IsTrue(host.Resources.InstancingManager.Add(instancing));
            var mesh = host.AddMesh(host.AddGeometry(3), host.AddMaterial());
            mesh.Instancing = instancing;
            instancings.Add(instancing);
            meshes.Add(mesh);
        }
        a.Frame();
        b.Frame();
        a.Frame();
        b.Frame();
        var streamB = b.GetStream(meshes[1]);
        var bufferB = streamB.Buffer;

        instancings[0].Transforms = [Instancing.Identity, Instancing.Identity];
        b.Frame();
        a.Frame();

        Assert.AreEqual(bufferB, streamB.Buffer, "The other engine uploaded its draws again.");
        Assert.AreEqual(2u, a.GetDraw(meshes[0]).InstanceCount);
    }

    [TestMethod]
    public void ChangeDispatchedDuringARebuild_IsAppliedByTheNextFrame()
    {
        using var host = new Host();
        var material = host.AddMaterial();
        var geometry = host.AddGeometry(3);
        var mesh = host.AddMesh(geometry, material);
        host.Frame();
        host.Frame();
        var stream = host.GetStream(mesh);

        // Any thread may dispatch the event while the draws, already collected, are being uploaded.
        var dispatched = false;
        ((MeshDrawStream)stream).MarkRebuildNeeded();
        host.Context.OnNextUpload = () =>
        {
            material.MaterialTypeName = nameof(PBRShadingMode.Unlit);
            host.Resources.ProcessEvents();
            dispatched = true;
        };
        Assert.IsTrue(stream.Update());
        Assert.IsTrue(dispatched);
        Assert.AreEqual((uint)PBRShadingMode.PBR, host.GetDraw(mesh).MaterialType);

        Assert.IsTrue(stream.Update());

        Assert.AreEqual((uint)PBRShadingMode.Unlit, host.GetDraw(mesh).MaterialType);
    }

    [TestMethod]
    public void ChangesBeforeATimedOutWait_AreAppliedOnceTheGpuResponds()
    {
        using var host = new Host();
        var material = host.AddMaterial();
        var mesh = host.AddMesh(host.AddGeometry(3), material);
        host.Frame();
        host.Frame();
        var added = host.AddGeometry(6);
        host.AddMaterial();
        host.Context.TimeOut = true;

        Assert.ThrowsExactly<GpuWaitTimeoutException>(host.Frame);
        Assert.ThrowsExactly<GpuWaitTimeoutException>(host.Frame);
        host.Context.TimeOut = false;
        host.Frame();

        Assert.AreEqual(3u, added.IndexOffset);
        Assert.AreEqual(9u, host.Resources.StaticMeshIndexData.Count);
        Assert.AreEqual(2u, host.Resources.PBRPropertyData.Count);
        Assert.AreEqual(2u, host.Resources.MeshInfoData.Count);
        Assert.AreEqual(3u, host.GetDraw(mesh).IndexCount);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void DrawsInADynamicStream_BindTheBufferHoldingTheirIndices(bool dynamicGeometry)
    {
        using var host = new Host();
        var geometry = new Geometry(isDynamic: dynamicGeometry)
        {
            Vertices = [new Vector4(0, 0, 0, 1), new Vector4(1, 0, 0, 1), new Vector4(0, 1, 0, 1)],
            Indices = [0u, 1u, 2u],
        };
        Assert.IsTrue(host.Resources.Geometries.Add(geometry).Valid);
        var instancing = new Instancing(true) { Transforms = [Instancing.Identity] };
        Assert.IsTrue(host.Resources.InstancingManager.Add(instancing));
        host.AddMesh(geometry, host.AddMaterial()).Instancing = instancing;
        host.Frame();

        var buffer = host.Scene.GetIndexBuffer(geometry);

        Assert.IsTrue(buffer.Valid);
        Assert.AreEqual(
            dynamicGeometry ? geometry.IndexBuffer : host.Resources.StaticMeshIndexData.Buffer,
            buffer
        );
    }

    [TestMethod]
    public void ManagersOfAnEngine_ShareItsChannel()
    {
        using var a = new Host();
        using var b = new Host();
        var received = 0;
        a.Resources.Events.Subscribe<GeometryUpdatedEvent>(_ => ++received);
        a.Resources.Events.Subscribe<MaterialPropsUpdatedEvent>(_ => ++received);

        Assert.AreNotSame(a.Resources.Events, b.Resources.Events);
        Assert.AreSame(a.Resources.Events, a.Resources.Geometries.Events);
        Assert.AreSame(a.Resources.Events, a.Resources.PBRPropertyManager.Events);
        Assert.AreSame(a.Resources.Events, a.Resources.InstancingManager.Events);
        b.AddGeometry(3);
        b.AddMaterial();
        b.Frame();
        a.Frame();
        Assert.AreEqual(0, received);

        a.AddGeometry(3);
        a.AddMaterial();
        a.Frame();
        Assert.IsTrue(received >= 2);
    }

    [TestMethod]
    public void EngineId_IsUniqueAndNamesTheChannel()
    {
        using var context = new ObservedContext();
        Assert.AreEqual(ResultCode.Ok, context.Initialize());
        var ids = new HashSet<int>();
        for (var i = 0; i < 3; ++i)
        {
            var services = new ServiceCollection();
            services.AddSingleton<IContext>(context);
            services.AddSingleton<IResourceManager, ResourceManager>();
            using var provider = services.BuildServiceProvider();
            using var engine = new Engine(new EngineConfig(provider));

            Assert.IsTrue(ids.Add(engine.Id));
            Assert.AreEqual($"Engine-{engine.Id}", engine.Events.Name);
        }
    }

    [TestMethod]
    public void AManagerWithItsOwnChannel_IsStillObserved()
    {
        using var context = new ObservedContext();
        Assert.AreEqual(ResultCode.Ok, context.Initialize());
        var services = new ServiceCollection();
        services.AddSingleton<IContext>(context);
        services.AddSingleton<IGeometryManager, GeometryManager>();
        using var provider = services.BuildServiceProvider();
        using var resources = new ResourceManager(provider);
        Assert.AreEqual(ResultCode.Ok, resources.Initialize());
        Assert.AreNotSame(resources.Events, resources.Geometries.Events);
        resources.Update();
        var version = resources.StaticMeshIndexData.LayoutVersion;

        resources.Geometries.Add(new Geometry([Vector4.UnitW, Vector4.One, Vector4.UnitX], [0u, 1u, 2u]));
        resources.ProcessEvents();
        resources.Update();

        Assert.AreNotEqual(version, resources.StaticMeshIndexData.LayoutVersion);
    }

    [TestMethod]
    public void GeometryDisposedAfterItsEngine_DoesNotThrow()
    {
        var host = new Host();
        var geometry = host.AddGeometry(3);
        host.Frame();
        host.Dispose();

        geometry.Dispose();
    }

    [TestMethod]
    public void DestroyingAMaterialUpdatedInTheSameFrame_DoesNotThrow()
    {
        using var host = new Host();
        host.AddMaterial();
        var last = host.AddMaterial();
        host.Frame();
        host.Frame();

        last.Metallic = 0.25f;
        last.Dispose();
        host.Frame();
    }
}
