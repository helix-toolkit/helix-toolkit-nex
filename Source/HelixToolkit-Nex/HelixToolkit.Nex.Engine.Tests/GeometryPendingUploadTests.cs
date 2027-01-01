using HelixToolkit.Nex.Geometries;

namespace HelixToolkit.Nex.Engine.Tests;

/// <summary>
/// The render loop and <see cref="GeometryManager.AddAsync"/> work on the same geometry while its
/// uploads are in flight (issues #183 and #184).
/// </summary>
[TestClass]
public sealed class GeometryPendingUploadTests
{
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
            lock (_uploads)
            {
                _uploads.Add(result => upload.Complete(result, target));
            }
            return upload;
        }

        public void CompleteUploads(ResultCode result = ResultCode.Ok)
        {
            Action<ResultCode>[] uploads;
            lock (_uploads)
            {
                uploads = [.. _uploads];
                _uploads.Clear();
            }
            foreach (var complete in uploads)
            {
                complete(result);
            }
        }
    }

    private static Geometry CreateGeometry() =>
        new([new Vector4(0, 0, 0, 1), new Vector4(1, 0, 0, 1), new Vector4(0, 1, 0, 1)], [0u, 1u, 2u]);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task FailedBuffer_IsReportedAfterTheOtherUploads(bool managed)
    {
        using var context = new DeferredUploadContext();
        Assert.AreEqual(ResultCode.Ok, context.Initialize());
        using var manager = new GeometryManager(context);
        using var geometry = CreateGeometry();
        geometry.VertexColors.AddRange([Vector4.One, Vector4.One, Vector4.One]);
        var created = 0;
        context.FailBufferCreation = _ => ++created == 2; // The first buffer is uploaded

        if (managed)
        {
            var add = manager.AddAsync(geometry);
            Assert.IsFalse(add.IsCompleted, "The upload still reads the vertices.");
            context.CompleteUploads();
            Assert.IsFalse((await add).Success);
        }
        else
        {
            var update = geometry.UpdateBuffersAsync(context, GeometryBufferType.All);
            Assert.IsFalse(update.IsCompleted, "The upload still reads the vertices.");
            context.CompleteUploads();
            Assert.AreEqual(ResultCode.OutOfMemory, await update);
        }
        Assert.IsFalse(geometry.HasPendingBufferUpdate);
    }

    [TestMethod]
    public async Task ChangesMadeDuringAnUpload_AreUploadedAfterIt()
    {
        using var context = new DeferredUploadContext();
        Assert.AreEqual(ResultCode.Ok, context.Initialize());
        using var manager = new GeometryManager(context);
        var geometry = CreateGeometry();
        var add = manager.AddAsync(geometry);
        Assert.IsTrue(geometry.HasPendingBufferUpdate);

        geometry.MarkDirty(GeometryBufferType.Vertex);
        manager.UpdateDirtyBuffers(context);
        Assert.IsTrue(
            geometry.BufferDirty.HasFlag(GeometryBufferType.Vertex),
            "The upload in flight could overwrite data written now."
        );

        context.CompleteUploads();
        Assert.IsTrue((await add).Success);
        Assert.IsTrue(
            geometry.BufferDirty.HasFlag(GeometryBufferType.Vertex),
            "Finishing the older upload lost the change."
        );

        manager.UpdateDirtyBuffers(context);
        Assert.AreEqual(GeometryBufferType.None, geometry.BufferDirty);
    }

    [TestMethod]
    public void ReplacingTheVertexPropsOfADynamicGeometry_UploadsThem()
    {
        using var context = new MockContext();
        Assert.AreEqual(ResultCode.Ok, context.Initialize());
        using var manager = new GeometryManager(context);
        var geometry = new Geometry(isDynamic: true) { Vertices = [new Vector4(0, 0, 0, 1)] };
        Assert.IsTrue(manager.Add(geometry).Valid);
        Assert.AreEqual(GeometryBufferType.None, geometry.BufferDirty);

        geometry.VertexProps = [new VertexProperties(Vector3.UnitY)];

        Assert.AreEqual(GeometryBufferType.VertexProp, geometry.BufferDirty);
        manager.UpdateDirtyBuffers(context);
        Assert.IsTrue(geometry.VertexPropsBuffer.Valid);
        Assert.AreEqual(GeometryBufferType.None, geometry.BufferDirty);
    }

    [TestMethod]
    public async Task RemovingAGeometryDuringItsUpload_FailsTheAdd()
    {
        using var context = new DeferredUploadContext();
        Assert.AreEqual(ResultCode.Ok, context.Initialize());
        using var manager = new GeometryManager(context);
        var geometry = CreateGeometry();
        var add = manager.AddAsync(geometry);

        Assert.IsTrue(manager.Remove(geometry));
        context.CompleteUploads();

        Assert.IsFalse((await add).Success);
        Assert.AreEqual(0, manager.Count);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task FailedUpload_FailsTheAdd_WhichCanBeRepeated(bool renderLoopFinishesFirst)
    {
        using var context = new DeferredUploadContext();
        Assert.AreEqual(ResultCode.Ok, context.Initialize());
        using var manager = new GeometryManager(context);
        var geometry = CreateGeometry();
        var add = manager.AddAsync(geometry);

        context.CompleteUploads(ResultCode.RuntimeError);
        if (renderLoopFinishesFirst)
        {
            manager.UpdateDirtyBuffers(context);
        }

        Assert.IsFalse((await add).Success);
        Assert.AreEqual(0, manager.Count);
        Assert.AreEqual(0, manager.TotalStaticIndexCount);
        Assert.IsFalse(geometry.Valid);

        add = manager.AddAsync(geometry);
        context.CompleteUploads();
        Assert.IsTrue((await add).Success);
        manager.UpdateDirtyBuffers(context);
        Assert.IsTrue(geometry.VertexBuffer.Valid);
        Assert.AreEqual(1, manager.Count);
    }

    [TestMethod]
    public async Task FailedUpdate_IsReportedAndRepeatedByTheRenderLoop()
    {
        using var context = new DeferredUploadContext();
        Assert.AreEqual(ResultCode.Ok, context.Initialize());
        using var manager = new GeometryManager(context);
        var geometry = CreateGeometry();
        Assert.IsTrue(manager.Add(geometry).Valid);
        var update = geometry.UpdateBuffersAsync(context, GeometryBufferType.Vertex);

        context.CompleteUploads(ResultCode.RuntimeError);

        Assert.AreEqual(ResultCode.RuntimeError, await update);
        Assert.AreEqual(GeometryBufferType.Vertex, geometry.BufferDirty);
        manager.UpdateDirtyBuffers(context);
        Assert.AreEqual(GeometryBufferType.None, geometry.BufferDirty);
    }

    [TestMethod]
    public async Task UpdateBuffers_WaitsForAnOlderUpload()
    {
        using var context = new DeferredUploadContext();
        Assert.AreEqual(ResultCode.Ok, context.Initialize());
        using var manager = new GeometryManager(context);
        var geometry = CreateGeometry();
        Assert.IsTrue(manager.Add(geometry).Valid);
        var older = geometry.UpdateBuffersAsync(context, GeometryBufferType.Vertex);

        var newer = Task.Run(() => geometry.UpdateBuffers(context, GeometryBufferType.Vertex));
        await Task.WhenAny(newer, Task.Delay(200));
        Assert.IsFalse(newer.IsCompleted, "The older upload could overwrite the data.");
        context.CompleteUploads();

        Assert.AreEqual(ResultCode.Ok, await newer.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.AreEqual(ResultCode.Ok, await older);
        Assert.IsFalse(geometry.HasPendingBufferUpdate);
    }

    [TestMethod]
    public async Task DisposedManager_RejectsGeometries()
    {
        using var context = new DeferredUploadContext();
        Assert.AreEqual(ResultCode.Ok, context.Initialize());
        var manager = new GeometryManager(context);
        manager.Dispose();

        Assert.IsFalse((await manager.AddAsync(CreateGeometry())).Success);
        Assert.IsFalse(manager.Add(CreateGeometry()).Valid);
    }

    [TestMethod]
    public async Task BackgroundAdds_WhileTheRenderLoopUpdates_KeepThePoolConsistent()
    {
        using var context = new DeferredUploadContext();
        Assert.AreEqual(ResultCode.Ok, context.Initialize());
        using var manager = new GeometryManager(context);
        using var indices = new ElementBuffer<uint>(context, 16, BufferUsageBits.Index, true);
        const int Workers = 4;
        const int PerWorker = 200;
        var adds = Enumerable
            .Range(0, Workers)
            .Select(w =>
                Task.Run(async () =>
                {
                    for (var i = 0; i < PerWorker; ++i)
                    {
                        var geometry = CreateGeometry();
                        Assert.IsTrue((await manager.AddAsync(geometry)).Success);
                        if (i % 2 == 0)
                        {
                            Assert.IsTrue(manager.Remove(geometry));
                        }
                    }
                })
            )
            .ToArray();

        var all = Task.WhenAll(adds);
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (!all.IsCompleted && DateTime.UtcNow < deadline)
        {
            context.CompleteUploads();
            manager.UpdateDirtyBuffers(context);
            Assert.AreEqual(ResultCode.Ok, manager.UploadStaticMeshIndices(indices));
            manager.GetDirtyCount();
            manager.GetGeometryById(0);
        }
        Assert.IsTrue(all.IsCompleted, "The background adds did not finish.");
        await all;

        Assert.AreEqual(Workers * PerWorker / 2, manager.Count);
        Assert.AreEqual(ResultCode.Ok, manager.UploadStaticMeshIndices(indices));
        Assert.AreEqual(manager.TotalStaticIndexCount, indices.Count);
        var offset = 0u;
        foreach (var geometry in manager)
        {
            Assert.IsFalse(geometry.HasPendingBufferUpdate);
            Assert.AreEqual(offset, geometry.IndexOffset);
            offset += geometry.IndexCount;
        }
    }

    /// <summary>Fails synchronous uploads while <see cref="Fail"/> is set.</summary>
    private sealed class FailingUploadContext : MockContext, IContext
    {
        public bool Fail { get; set; }

        ResultCode IContext.Upload(in BufferHandle handle, uint offset, nint data, uint size) =>
            Fail ? ResultCode.RuntimeError : Upload(handle, offset, data, size);
    }

    /// <summary>Throws from uploads like a context whose GPU hangs.</summary>
    private sealed class ThrowingUploadContext : MockContext, IContext
    {
        public bool Throws { get; set; } = true;

        AsyncUploadHandle<BufferHandle> IContext.UploadAsync<T>(
            in BufferHandle handle,
            uint offset,
            T[] data,
            uint count
        ) =>
            Throws
                ? throw new GpuWaitTimeoutException("Simulated hang.")
                : AsyncUploadHandle<BufferHandle>.CreateCompleted(ResultCode.Ok, handle);

        ResultCode IContext.Upload(in BufferHandle handle, uint offset, nint data, uint size) =>
            Throws ? throw new GpuWaitTimeoutException("Simulated hang.") : ResultCode.Ok;
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ThrowingUpload_RemovesTheGeometry_WhichCanBeAddedAgain(bool async)
    {
        using var context = new ThrowingUploadContext();
        Assert.AreEqual(ResultCode.Ok, context.Initialize());
        using var manager = new GeometryManager(context);
        var geometry = CreateGeometry();
        async Task<bool> AddAsync() =>
            async ? (await manager.AddAsync(geometry)).Success : manager.Add(geometry).Valid;

        await Assert.ThrowsExactlyAsync<GpuWaitTimeoutException>(AddAsync);

        Assert.AreEqual(0, manager.Count);
        Assert.AreEqual(0, manager.TotalStaticIndexCount);

        context.Throws = false;
        Assert.IsTrue(await AddAsync());
        Assert.AreEqual(3, manager.TotalStaticIndexCount);
    }

    [TestMethod]
    public void FailedSynchronousUpload_IsRepeatedByTheRenderLoop()
    {
        using var context = new FailingUploadContext();
        Assert.AreEqual(ResultCode.Ok, context.Initialize());
        using var manager = new GeometryManager(context);
        var geometry = CreateGeometry();
        Assert.IsTrue(manager.Add(geometry).Valid);
        geometry.MarkDirty(GeometryBufferType.Vertex);

        context.Fail = true;
        manager.UpdateDirtyBuffers(context);
        Assert.IsTrue(geometry.BufferDirty.HasFlag(GeometryBufferType.Vertex), "The change is lost.");
        context.Fail = false;
        manager.UpdateDirtyBuffers(context);

        Assert.IsFalse(geometry.BufferDirty.HasFlag(GeometryBufferType.Vertex));
    }
}
