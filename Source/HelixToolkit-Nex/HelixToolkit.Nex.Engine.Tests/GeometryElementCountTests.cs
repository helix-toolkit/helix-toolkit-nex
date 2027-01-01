using System.Runtime.InteropServices;
using HelixToolkit.Nex.ECS;
using HelixToolkit.Nex.Geometries;
using HelixToolkit.Nex.Maths;
using HelixToolkit.Nex.Rendering;
using HelixToolkit.Nex.Rendering.Components;
using HelixToolkit.Nex.Rendering.DrawStreams;
using HelixToolkit.Nex.Scene;
using HelixToolkit.Nex.Shaders;
using HelixToolkit.Nex.Shaders.Frag;
using Microsoft.Extensions.DependencyInjection;

namespace HelixToolkit.Nex.Engine.Tests;

/// <summary>
/// The draw commands store how many indices or vertices their geometry has. They must follow a geometry that
/// changes its size, in the same frame that uploads the new data.
/// </summary>
[TestClass]
public sealed class GeometryElementCountTests
{
    private sealed class Scene : IDisposable
    {
        private readonly ServiceProvider _services;
        private ulong _frame;

        public MockContext Context { get; }
        public WorldDataProvider Provider { get; }
        public World World => Provider.World;

        public Scene(MockContext? context = null)
        {
            Context = context ?? new MockContext();
            Context.Initialize();
            _services = new ServiceCollection()
                .AddSingleton<IContext>(Context)
                .AddSingleton<IResourceManager, ResourceManager>()
                .BuildServiceProvider();
            Provider = new WorldDataProvider(_services);
            Assert.AreEqual(ResultCode.Ok, Provider.ResourceManager.Initialize());
            Assert.IsTrue(Provider.Initialize());
        }

        public Geometry Add(Geometry geometry)
        {
            Assert.IsTrue(Provider.ResourceManager.Geometries.Add(geometry).Valid);
            return geometry;
        }

        public MeshNode AddMesh(Geometry geometry) =>
            new(World, "Mesh")
            {
                Geometry = geometry,
                MaterialProperties = Provider.ResourceManager.PBRPropertyManager.Create(PBRShadingMode.PBR),
            };

        public void Update()
        {
            Provider.ResourceManager.ProcessEvents(); // Like Engine.BeginFrame
            ++_frame;
            Assert.IsTrue(Provider.Update(new FrameInfo(_frame, TimeSpan.FromSeconds(_frame))));
        }

        public MeshInfo GetMeshInfo(Geometry geometry)
        {
            var infos = new MeshInfo[geometry.Id + 1];
            var pin = GCHandle.Alloc(infos, GCHandleType.Pinned);
            try
            {
                var size = (uint)infos.Length * MeshInfo.SizeInBytes;
                var buffer = Provider.ResourceManager.MeshInfoData.Buffer;
                Assert.AreEqual(ResultCode.Ok, Context.Download(buffer, pin.AddrOfPinnedObject(), size));
            }
            finally
            {
                pin.Free();
            }
            return infos[geometry.Id];
        }

        public void Dispose()
        {
            Provider.Dispose();
            _services.Dispose();
            Context.Dispose();
        }
    }

    /// <summary>Keeps async buffer uploads in flight until the test completes them.</summary>
    private sealed class DeferredUploadContext : MockContext, IContext
    {
        private readonly List<Action<ResultCode>> _uploads = [];

        AsyncUploadHandle<BufferHandle> IContext.UploadAsync<T>(
            in BufferHandle handle,
            uint offset,
            T[] data,
            uint count
        )
        {
            var upload = new AsyncUploadHandle<BufferHandle>();
            var target = handle;
            _uploads.Add(result => upload.Complete(result, target));
            return upload;
        }

        public void CompleteUploads(ResultCode result)
        {
            foreach (var complete in _uploads)
            {
                complete(result);
            }
            _uploads.Clear();
        }
    }

    private static Geometry CreateLine(bool colors = false)
    {
        var geometry = new Geometry([new(0, 0, 0, 1), new(1, 0, 0, 1)], Topology.Line);
        if (colors)
        {
            geometry.VertexColors.Add(Vector4.One);
            geometry.VertexColors.Add(Vector4.One);
        }
        return geometry;
    }

    private static void AddLines(Geometry geometry, int count)
    {
        for (var i = 0; i < count * 2; ++i)
        {
            geometry.Vertices.Add(new Vector4(i, 0, 0, 1));
        }
    }

    private static LineDraw? FindLine(Scene scene, Node node) =>
        FindDraw(scene.Provider.LineDrawStreams.AllStreams, node);

    private static T? FindDraw<T>(AllStreamsEnumerable<T> streams, Node node)
        where T : unmanaged
    {
        foreach (var stream in streams)
        {
            var (draw, slot) = stream.GetDraw(node.Entity);
            if (slot >= 0)
            {
                return draw;
            }
        }
        return null;
    }

    private static void Fill(Geometry geometry, int triangles)
    {
        geometry.Vertices.Clear();
        geometry.Indices.Clear();
        for (var i = 0; i < triangles * 3; ++i)
        {
            geometry.Vertices.Add(new Vector4(i, i % 3, 0, 1));
            geometry.Indices.Add((uint)i);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void DynamicMesh_DrawsNewIndexCount(bool replaceLists)
    {
        using var scene = new Scene();
        var geometry = new Geometry(isDynamic: true);
        Fill(geometry, 2);
        var node = scene.AddMesh(scene.Add(geometry));
        scene.Update();
        Assert.AreEqual(6u, FindDraw(scene.Provider.MeshDrawStreams.AllStreams, node)!.Value.IndexCount);

        foreach (var triangles in new[] { 50, 1, 0, 7 })
        {
            if (replaceLists)
            {
                var source = new Geometry();
                Fill(source, triangles);
                geometry.Vertices = source.Vertices;
                geometry.Indices = source.Indices;
            }
            else
            {
                Fill(geometry, triangles);
                geometry.MarkDirty(GeometryBufferType.Vertex | GeometryBufferType.Index);
            }
            scene.Update();

            // An empty mesh has no draw at all. The renderers would report an error for it in every frame.
            var draw = FindDraw(scene.Provider.MeshDrawStreams.AllStreams, node);
            Assert.AreEqual(triangles == 0 ? null : (uint)triangles * 3, draw?.IndexCount);
            // The draw must not use its new size with the buffers from before
            var info = scene.GetMeshInfo(geometry);
            Assert.AreEqual(geometry.VertexBuffer.GpuAddress, info.VertexBufferAddress);
            Assert.AreEqual(geometry.IndexBuffer.GpuAddress, info.IndexBufferAddress);
        }
    }

    [TestMethod]
    public void DynamicMesh_IndicesWithoutTheirVertices_AreNotDrawn()
    {
        using var scene = new Scene();
        var geometry = new Geometry(isDynamic: true);
        Fill(geometry, 2);
        var node = scene.AddMesh(scene.Add(geometry));
        scene.Update();

        Fill(geometry, 50);
        geometry.UpdateBuffers(scene.Context, GeometryBufferType.Index);
        scene.Update();
        Assert.AreEqual(0, geometry.DrawableIndexCount);
        Assert.IsNull(FindDraw(scene.Provider.MeshDrawStreams.AllStreams, node));

        geometry.UpdateBuffers(scene.Context, GeometryBufferType.Vertex);
        scene.Update();
        Assert.AreEqual(150u, FindDraw(scene.Provider.MeshDrawStreams.AllStreams, node)!.Value.IndexCount);

        // The old indices refer to vertices that are gone
        Fill(geometry, 1);
        geometry.UpdateBuffers(scene.Context, GeometryBufferType.Vertex);
        scene.Update();
        Assert.IsNull(FindDraw(scene.Provider.MeshDrawStreams.AllStreams, node));

        geometry.UpdateBuffers(scene.Context, GeometryBufferType.Index);
        scene.Update();
        Assert.AreEqual(3u, FindDraw(scene.Provider.MeshDrawStreams.AllStreams, node)!.Value.IndexCount);
    }

    [TestMethod]
    public void EmptyMesh_ChangeOfItsNode_LeavesOtherDrawsAlone()
    {
        using var scene = new Scene();
        var first = new Geometry(isDynamic: true);
        Fill(first, 2);
        var second = new Geometry(isDynamic: true);
        Fill(second, 3);
        var firstNode = scene.AddMesh(scene.Add(first));
        var secondNode = scene.AddMesh(scene.Add(second));
        scene.Update();

        Fill(first, 0);
        first.MarkDirty(GeometryBufferType.Vertex | GeometryBufferType.Index);
        scene.Update();
        firstNode.Entity.NotifyComponentChanged<MeshDrawInfo>();
        scene.Update();

        var streams = scene.Provider.MeshDrawStreams.AllStreams;
        Assert.IsNull(FindDraw(streams, firstNode));
        var draw = FindDraw(streams, secondNode)!.Value;
        Assert.AreEqual(9u, draw.IndexCount);
        Assert.AreEqual((uint)secondNode.Entity.Id, draw.EntityId);
    }

    [TestMethod]
    public void GeometryRemovedAndAddedAgain_DrawsNewId()
    {
        using var scene = new Scene();
        var geometries = scene.Provider.ResourceManager.Geometries;
        var geometry = scene.Add(new Geometry([new(0, 0, 0, 1), new(1, 0, 0, 1)], Topology.Line));
        var node = new LineNode(scene.World, "Line") { Geometry = geometry };
        scene.Update();
        var oldId = geometry.Id;

        Assert.IsTrue(geometries.Remove(geometry));
        scene.Update();
        Assert.IsNull(FindDraw(scene.Provider.LineDrawStreams.AllStreams, node));

        var other = scene.Add(new Geometry([new(0, 0, 0, 1), new(1, 0, 0, 1)], Topology.Line));
        Assert.AreEqual(oldId, other.Id);
        scene.Add(geometry);
        scene.Update();
        Assert.AreEqual(geometry.Id, FindDraw(scene.Provider.LineDrawStreams.AllStreams, node)!.Value.MeshId);

        // Both in one frame, so that the old draw still exists
        Assert.IsTrue(geometries.Remove(geometry));
        scene.Add(new Geometry([new(0, 0, 0, 1), new(1, 0, 0, 1)], Topology.Line));
        scene.Add(geometry);
        scene.Update();
        Assert.AreEqual(geometry.Id, FindDraw(scene.Provider.LineDrawStreams.AllStreams, node)!.Value.MeshId);
    }

    [TestMethod]
    public void ReplacedGeometry_IsTracked()
    {
        using var scene = new Scene();
        var old = scene.Add(CreateLine());
        var current = scene.Add(CreateLine());
        var node = new LineNode(scene.World, "Line") { Geometry = old };
        var sibling = new LineNode(scene.World, "Sibling") { Geometry = old };
        scene.Update();
        node.Geometry = current;
        scene.Update();

        foreach (var geometry in new[] { old, current })
        {
            geometry.Vertices.Add(new Vector4(2, 0, 0, 1));
            geometry.Vertices.Add(new Vector4(3, 0, 0, 1));
            geometry.MarkDirty(GeometryBufferType.Vertex);
            scene.Update();
            var streams = scene.Provider.LineDrawStreams.AllStreams;
            Assert.AreEqual(2u, FindDraw(streams, sibling)!.Value.LineCount);
            Assert.AreEqual(geometry == old ? 1u : 2u, FindDraw(streams, node)!.Value.LineCount);
        }
    }

    [TestMethod]
    public void MoreChangesThanTheLogHolds_AreAllDrawn()
    {
        using var scene = new Scene();
        var nodes = new List<(LineNode Node, Geometry Geometry)>();
        for (var i = 0; i < 1100; ++i)
        {
            var geometry = scene.Add(new Geometry([new(0, 0, 0, 1), new(1, 0, 0, 1)], Topology.Line));
            nodes.Add((new LineNode(scene.World, "Line") { Geometry = geometry }, geometry));
        }
        scene.Update();
        var geometries = scene.Provider.ResourceManager.Geometries;
        var version = geometries.ChangeVersion;
        foreach (var (_, geometry) in nodes)
        {
            geometry.Vertices.Add(new Vector4(2, 0, 0, 1));
            geometry.Vertices.Add(new Vector4(3, 0, 0, 1));
            geometry.MarkDirty(GeometryBufferType.Vertex);
        }
        scene.Update();

        var changed = new List<Geometry>();
        Assert.IsFalse(geometries.TryGetChanges(version, changed));
        Assert.IsTrue(geometries.TryGetChanges(geometries.ChangeVersion - 1, changed));
        Assert.HasCount(1, changed);
        foreach (var (node, _) in nodes)
        {
            Assert.AreEqual(2u, FindDraw(scene.Provider.LineDrawStreams.AllStreams, node)!.Value.LineCount);
        }
    }

    [TestMethod]
    public void MeshInfo_IsUploadedOncePerChange()
    {
        using var scene = new Scene();
        var geometry = new Geometry(isDynamic: true);
        Fill(geometry, 2);
        scene.AddMesh(scene.Add(geometry));
        scene.Update();
        scene.Update();
        var info = scene.Provider.ResourceManager.MeshInfoData;
        var marker = new MeshInfo { SphereRadius = 1234 };

        Fill(geometry, 50);
        geometry.MarkDirty(GeometryBufferType.Vertex | GeometryBufferType.Index);
        scene.Update();
        Assert.AreEqual(geometry.VertexBuffer.GpuAddress, scene.GetMeshInfo(geometry).VertexBufferAddress);

        // Another upload would replace the marker
        unsafe
        {
            var offset = geometry.Id * MeshInfo.SizeInBytes;
            Assert.AreEqual(
                ResultCode.Ok,
                scene.Context.Upload(info.Buffer, offset, (nint)(&marker), MeshInfo.SizeInBytes)
            );
        }
        scene.Update();
        Assert.AreEqual(1234f, scene.GetMeshInfo(geometry).SphereRadius);

        for (var i = 0; i < geometry.Vertices.Count; ++i)
        {
            geometry.VertexColors.Add(Vector4.One);
        }
        geometry.MarkDirty(GeometryBufferType.VertexColor);
        scene.Update();
        Assert.AreNotEqual(1234f, scene.GetMeshInfo(geometry).SphereRadius);
    }

    [TestMethod]
    public void BoundsUpdatedAfterTheUpload_ReachTheGpu()
    {
        using var scene = new Scene();
        var geometry = scene.Add(CreateLine());
        _ = new LineNode(scene.World, "Line") { Geometry = geometry };
        scene.Update();
        geometry.Vertices[1] = new Vector4(50, 0, 0, 1);
        geometry.MarkDirty(GeometryBufferType.Vertex);
        scene.Update();
        scene.Update();

        geometry.UpdateBounds();
        scene.Update();
        var info = scene.GetMeshInfo(geometry);
        Assert.AreEqual(50f, info.BoxMax.X);
        Assert.AreEqual(geometry.BoundingSphereLocal.Radius, info.SphereRadius);

        // Nothing is published if the bounds stay the same
        var version = scene.Provider.ResourceManager.Geometries.ChangeVersion;
        geometry.IsBoundDirty = true;
        geometry.UpdateBounds();
        Assert.AreEqual(version, scene.Provider.ResourceManager.Geometries.ChangeVersion);
    }

    [TestMethod]
    public void ColorsThatDidNotGrow_AreNotUsed()
    {
        using var scene = new Scene();
        var geometry = scene.Add(CreateLine(colors: true));
        var node = new LineNode(scene.World, "Line") { Geometry = geometry };
        scene.Update();
        Assert.AreNotEqual(0ul, scene.GetMeshInfo(geometry).VertexColorBufferAddress);

        AddLines(geometry, 1000);
        geometry.MarkDirty(GeometryBufferType.Vertex);
        scene.Update();
        Assert.AreEqual(1001u, FindLine(scene, node)!.Value.LineCount);
        Assert.AreEqual(0ul, scene.GetMeshInfo(geometry).VertexColorBufferAddress);

        while (geometry.VertexColors.Count < geometry.Vertices.Count)
        {
            geometry.VertexColors.Add(Vector4.One);
        }
        geometry.MarkDirty(GeometryBufferType.VertexColor);
        scene.Update();
        var address = scene.GetMeshInfo(geometry).VertexColorBufferAddress;
        Assert.AreNotEqual(0ul, address);
        Assert.AreEqual(geometry.VertexColorBuffer.GpuAddress, address);
    }

    [TestMethod]
    public void VertexPropsThatDidNotGrow_AreNotUsed()
    {
        using var scene = new Scene();
        var geometry = new Geometry(isDynamic: true);
        Fill(geometry, 2);
        for (var i = 0; i < geometry.Vertices.Count; ++i)
        {
            geometry.VertexProps.Add(new VertexProperties(Vector3.UnitZ));
        }
        scene.AddMesh(scene.Add(geometry));
        scene.Update();
        Assert.AreNotEqual(0ul, scene.GetMeshInfo(geometry).VertexPropsBufferAddress);

        Fill(geometry, 50);
        geometry.MarkDirty(GeometryBufferType.Vertex | GeometryBufferType.Index);
        scene.Update();
        Assert.AreEqual(0ul, scene.GetMeshInfo(geometry).VertexPropsBufferAddress);
    }

    [TestMethod]
    public void BufferThatCannotGrow_KeepsItsFormerData_UntilItCan()
    {
        using var scene = new Scene();
        var line = scene.Add(CreateLine());
        var lineNode = new LineNode(scene.World, "Line") { Geometry = line };
        var mesh = new Geometry(isDynamic: true);
        Fill(mesh, 2);
        var meshNode = scene.AddMesh(scene.Add(mesh));
        scene.Update();

        AddLines(line, 1000);
        line.MarkDirty(GeometryBufferType.Vertex);
        Fill(mesh, 1000);
        mesh.MarkDirty(GeometryBufferType.Index);
        scene.Context.FailBufferCreation = desc => desc.DataSize > 10_000;
        scene.Update();
        Assert.AreEqual(1u, FindLine(scene, lineNode)!.Value.LineCount);
        Assert.AreEqual(6u, FindDraw(scene.Provider.MeshDrawStreams.AllStreams, meshNode)!.Value.IndexCount);
        Assert.AreEqual(line.VertexBuffer.GpuAddress, scene.GetMeshInfo(line).VertexBufferAddress);

        scene.Context.FailBufferCreation = null;
        mesh.MarkDirty(GeometryBufferType.Vertex);
        scene.Update();
        Assert.AreEqual(1001u, FindLine(scene, lineNode)!.Value.LineCount);
        Assert.AreEqual(3000u, FindDraw(scene.Provider.MeshDrawStreams.AllStreams, meshNode)!.Value.IndexCount);
    }

    [TestMethod]
    [DataRow(ResultCode.Ok)]
    [DataRow(ResultCode.RuntimeError)]
    public void AsyncGrowth_DrawsOldBuffersUntilItCompletes(ResultCode result)
    {
        using var context = new DeferredUploadContext();
        using var scene = new Scene(context);
        var geometry = scene.Add(CreateLine(colors: true));
        var node = new LineNode(scene.World, "Line") { Geometry = geometry };
        scene.Update();
        BufferHandle oldBuffer = geometry.VertexBuffer;
        var before = scene.GetMeshInfo(geometry);

        AddLines(geometry, 1000);
        while (geometry.VertexColors.Count < geometry.Vertices.Count)
        {
            geometry.VertexColors.Add(Vector4.One);
        }
        var update = geometry.UpdateBuffersAsync(
            context,
            GeometryBufferType.Vertex | GeometryBufferType.VertexColor
        );
        for (var i = 0; i < 3; ++i)
        {
            scene.Update();
            Assert.AreEqual(oldBuffer, (BufferHandle)geometry.VertexBuffer);
            Assert.AreEqual(1u, FindLine(scene, node)!.Value.LineCount);
            Assert.AreEqual(before.VertexBufferAddress, scene.GetMeshInfo(geometry).VertexBufferAddress);
            Assert.AreEqual(before.VertexColorBufferAddress, scene.GetMeshInfo(geometry).VertexColorBufferAddress);
        }

        context.CompleteUploads(result);
        Assert.AreEqual(result, update.GetAwaiter().GetResult());
        Assert.AreEqual(oldBuffer, (BufferHandle)geometry.VertexBuffer);
        Assert.AreEqual(2, geometry.UploadedVertexCount);
        scene.Update(); // Repeats a failed upload
        Assert.AreNotEqual(oldBuffer, (BufferHandle)geometry.VertexBuffer);
        Assert.AreEqual(1001u, FindLine(scene, node)!.Value.LineCount);
        var after = scene.GetMeshInfo(geometry);
        Assert.AreEqual(geometry.VertexBuffer.GpuAddress, after.VertexBufferAddress);
        Assert.AreEqual(geometry.VertexColorBuffer.GpuAddress, after.VertexColorBufferAddress);
        Assert.AreNotEqual(0ul, after.VertexColorBufferAddress);
    }

    [TestMethod]
    public void RemovedDuringAsyncGrowth_IsNotApplied()
    {
        using var context = new DeferredUploadContext();
        using var scene = new Scene(context);
        var geometry = scene.Add(CreateLine());
        AddLines(geometry, 10);
        _ = geometry.UpdateBuffersAsync(context, GeometryBufferType.Vertex);
        Assert.IsTrue(geometry.HasPendingBufferUpdate);

        scene.Provider.ResourceManager.Geometries.Remove(geometry);
        context.CompleteUploads(ResultCode.Ok);
        scene.Update();
        Assert.IsFalse(geometry.VertexBuffer.Valid);
        Assert.AreEqual(0, geometry.UploadedVertexCount);
    }

    [TestMethod]
    public void DynamicMesh_OtherDrawsStay()
    {
        using var scene = new Scene();
        var first = new Geometry(isDynamic: true);
        Fill(first, 2);
        var second = new Geometry(isDynamic: true);
        Fill(second, 3);
        var firstNode = scene.AddMesh(scene.Add(first));
        var secondNode = scene.AddMesh(scene.Add(second));
        scene.Update();

        Fill(first, 5);
        first.MarkDirty(GeometryBufferType.Vertex | GeometryBufferType.Index);
        scene.Update();

        var streams = scene.Provider.MeshDrawStreams.AllStreams;
        Assert.AreEqual(15u, FindDraw(streams, firstNode)!.Value.IndexCount);
        Assert.AreEqual(9u, FindDraw(streams, secondNode)!.Value.IndexCount);
    }

    [TestMethod]
    public void UploadFinishedWhileTheDrawsAreUpdated_IsUsedInTheNextFrame()
    {
        using var scene = new Scene();
        var line = scene.Add(CreateLine());
        var node = new LineNode(scene.World, "Line") { Geometry = line };
        scene.Update();

        // The mesh draws are updated before the line draws and need a larger buffer
        var mesh = new Geometry(isDynamic: true);
        Fill(mesh, 2);
        scene.Add(mesh);
        for (var i = 0; i < 2000; ++i)
        {
            scene.AddMesh(mesh);
        }
        var uploaded = false;
        scene.Context.FailBufferCreation = desc =>
        {
            if (!uploaded && desc.Usage.HasFlag(BufferUsageBits.Indirect))
            {
                uploaded = true;
                var thread = new Thread(() =>
                {
                    AddLines(line, 1000);
                    line.UpdateBuffers(scene.Context, GeometryBufferType.Vertex);
                });
                thread.Start();
                thread.Join();
            }
            return false;
        };
        foreach (var count in new[] { 1u, 1001u })
        {
            scene.Update();
            Assert.IsTrue(uploaded);
            Assert.AreEqual(count, FindLine(scene, node)?.LineCount);
            Assert.AreEqual((int)count * 2, line.UploadedVertexCount);
            Assert.AreEqual(line.VertexBuffer.GpuAddress, scene.GetMeshInfo(line).VertexBufferAddress);
        }
    }

    [TestMethod]
    public void Lines_DrawNewLineCount()
    {
        using var scene = new Scene();
        var geometry = scene.Add(new Geometry([new(0, 0, 0, 1), new(1, 0, 0, 1)], Topology.Line));
        var node = new LineNode(scene.World, "Line") { Geometry = geometry };
        scene.Update();
        Assert.AreEqual(1u, FindDraw(scene.Provider.LineDrawStreams.AllStreams, node)!.Value.LineCount);

        geometry.Vertices.Add(new Vector4(2, 0, 0, 1));
        geometry.Vertices.Add(new Vector4(3, 0, 0, 1));
        geometry.MarkDirty(GeometryBufferType.Vertex);
        scene.Update();
        Assert.AreEqual(2u, FindDraw(scene.Provider.LineDrawStreams.AllStreams, node)!.Value.LineCount);
    }

    [TestMethod]
    public void Lines_ChangeThatIsNotUploaded_KeepsOldCount()
    {
        using var scene = new Scene();
        var geometry = scene.Add(new Geometry([new(0, 0, 0, 1), new(1, 0, 0, 1)], Topology.Line));
        var other = scene.Add(new Geometry([new(0, 0, 0, 1), new(1, 0, 0, 1)], Topology.Line));
        var node = new LineNode(scene.World, "Line") { Geometry = geometry };
        scene.Update();

        // Not marked as dirty, so its buffer still has one line while the other geometry is uploaded
        geometry.Vertices.Add(new Vector4(2, 0, 0, 1));
        geometry.Vertices.Add(new Vector4(3, 0, 0, 1));
        other.Vertices.Add(new Vector4(2, 0, 0, 1));
        other.Vertices.Add(new Vector4(3, 0, 0, 1));
        other.MarkDirty(GeometryBufferType.Vertex);
        scene.Update();
        Assert.AreEqual(1u, FindDraw(scene.Provider.LineDrawStreams.AllStreams, node)!.Value.LineCount);

        // Creates the draw again
        node.LineColor = new Color4(1, 0, 0, 1);
        scene.Update();
        var draw = FindDraw(scene.Provider.LineDrawStreams.AllStreams, node)!.Value;
        Assert.AreEqual(new Color4(1, 0, 0, 1).EncodeToUInt(), draw.LineColor);
        Assert.AreEqual(1u, draw.LineCount);

        // Creates all draws again
        _ = new LineNode(scene.World, "Another line") { Geometry = other };
        scene.Update();
        Assert.AreEqual(1u, FindDraw(scene.Provider.LineDrawStreams.AllStreams, node)!.Value.LineCount);

        geometry.MarkDirty(GeometryBufferType.Vertex);
        scene.Update();
        Assert.AreEqual(2u, FindDraw(scene.Provider.LineDrawStreams.AllStreams, node)!.Value.LineCount);
    }

    [TestMethod]
    public void Points_AppearGrowAndDisappear()
    {
        using var scene = new Scene();
        var geometry = scene.Add(new Geometry(Topology.Point, isDynamic: true));
        var node = new PointCloudNode(scene.World, "Points") { Geometry = geometry };
        scene.Update();
        Assert.IsNull(FindDraw(scene.Provider.PointDrawStreams.AllStreams, node));

        foreach (var count in new[] { 3, 100, 2 })
        {
            geometry.Vertices.Clear();
            for (var i = 0; i < count; ++i)
            {
                geometry.Vertices.Add(new Vector4(i, 0, 0, 1));
            }
            geometry.MarkDirty(GeometryBufferType.Vertex);
            scene.Update();
            var draw = FindDraw(scene.Provider.PointDrawStreams.AllStreams, node)!.Value;
            Assert.AreEqual((uint)count, draw.PointCount);
            Assert.AreEqual((uint)count, draw.InstanceCount);
        }

        geometry.Vertices.Clear();
        geometry.MarkDirty(GeometryBufferType.Vertex);
        scene.Update();
        foreach (var stream in scene.Provider.PointDrawStreams.AllStreams)
        {
            Assert.AreEqual(0u, stream.Count);
        }
    }

    [TestMethod]
    public void EditedDynamicGeometry_LeavesTheBuffersOfSubmittedFramesAlone()
    {
        var context = new MockContext { CompleteSubmitsImmediately = false };
        using var scene = new Scene(context);
        var geometry = new Geometry(isDynamic: true);
        Fill(geometry, 2);
        scene.AddMesh(scene.Add(geometry));
        var inFlight = new Queue<(SubmitHandle Submit, BufferHandle Buffer, float Value)>();
        var buffers = new HashSet<BufferHandle>();
        for (var frame = 0; frame < 20; ++frame)
        {
            if (inFlight.Count == 2)
            {
                context.CompleteSubmit(inFlight.Dequeue().Submit); // Like Engine.BeginFrame
            }
            geometry.Vertices[0] = new Vector4(frame, 0, 0, 1);
            geometry.MarkDirty(GeometryBufferType.Vertex);
            scene.Update();
            foreach (var (_, buffer, value) in inFlight)
            {
                Assert.AreEqual(value, ReadFirst(buffer), $"Frame {frame} changed a buffer that is in flight.");
            }
            Assert.AreEqual(frame, ReadFirst(geometry.VertexBuffer));
            buffers.Add(geometry.VertexBuffer);
            var submit = ((IContext)context).Submit(context.AcquireCommandBuffer(), default, default);
            inFlight.Enqueue((submit, geometry.VertexBuffer, frame));
        }
        Assert.IsLessThanOrEqualTo(4, buffers.Count, "The buffers are not used again.");

        float ReadFirst(BufferHandle buffer)
        {
            unsafe
            {
                Vector4 value;
                Assert.AreEqual(ResultCode.Ok, context.Download(buffer, (nint)(&value), (uint)sizeof(Vector4)));
                return value.X;
            }
        }
    }

    [TestMethod]
    public void StaticMesh_DrawsNewIndicesInTheSameFrame()
    {
        using var scene = new Scene();
        var first = new Geometry();
        Fill(first, 2);
        var second = new Geometry();
        Fill(second, 3);
        var firstNode = scene.AddMesh(scene.Add(first));
        var secondNode = scene.AddMesh(scene.Add(second));
        AssertDraws(6, 9);

        Fill(first, 50);
        first.MarkDirty(GeometryBufferType.Vertex | GeometryBufferType.Index);
        AssertDraws(150, 9);

        void AssertDraws(uint firstCount, uint secondCount)
        {
            scene.Update();
            var streams = scene.Provider.MeshDrawStreams.AllStreams;
            var (a, b) = (FindDraw(streams, firstNode)!.Value, FindDraw(streams, secondNode)!.Value);
            Assert.AreEqual((0u, firstCount), (a.FirstIndex, a.IndexCount));
            Assert.AreEqual((firstCount, secondCount), (b.FirstIndex, b.IndexCount));
            Assert.AreEqual(firstCount + secondCount, scene.Provider.StaticMeshIndexData.Count);
        }
    }

    [TestMethod]
    public async Task Update_IsVisibleOnceTheRenderLoopCommitsIt()
    {
        using var context = new MockContext();
        context.Initialize();
        using var manager = new GeometryManager(context);
        var geometry = new Geometry([new(0, 0, 0, 1), new(1, 0, 0, 1)], Topology.Line);
        Assert.IsTrue((await manager.AddAsync(geometry)).Success);
        Assert.AreEqual(0, geometry.UploadedVertexCount);
        manager.UpdateDirtyBuffers(context);
        Assert.AreEqual(2, geometry.UploadedVertexCount);

        foreach (var async in new[] { false, true })
        {
            var version = manager.ChangeVersion;
            var count = geometry.UploadedVertexCount;
            geometry.Vertices.Add(new Vector4(2, 0, 0, 1));
            var result = async
                ? await geometry.UpdateBuffersAsync(context, GeometryBufferType.Vertex)
                : geometry.UpdateBuffers(context, GeometryBufferType.Vertex);
            Assert.AreEqual(ResultCode.Ok, result);
            Assert.AreEqual(count, geometry.UploadedVertexCount);
            Assert.AreEqual(version, manager.ChangeVersion);

            manager.UpdateDirtyBuffers(context);
            Assert.AreEqual(count + 1, geometry.UploadedVertexCount);
            Assert.AreEqual(version + 1, manager.ChangeVersion);
        }

        manager.Remove(geometry);
        Assert.AreEqual(0, geometry.UploadedVertexCount);
    }
}
