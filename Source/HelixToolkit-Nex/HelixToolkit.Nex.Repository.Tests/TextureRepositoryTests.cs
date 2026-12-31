using FsCheck;
using FsCheck.Fluent;
using HelixToolkit.Nex.Graphics.Mock;
using HelixToolkit.Nex.Textures;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace HelixToolkit.Nex.Repository.Tests;

/// <summary>
/// Tests for <see cref="TextureRepository"/> lifecycle, cache behavior, and async creation.
/// </summary>
[TestClass]
public class TextureRepositoryTests
{
    // -------------------------------------------------------------------------
    // Helper: create a minimal 1x1 RGBA PNG stream
    // -------------------------------------------------------------------------

    private static MemoryStream CreateMinimalPngStream()
    {
        var img = Image.New2D(1, 1, 1, Format.RGBA_UN8);
        unsafe
        {
            var pb = img.GetPixelBuffer(0, 0);
            var ptr = (byte*)pb.DataPointer;
            ptr[0] = 255; // R
            ptr[1] = 0; // G
            ptr[2] = 0; // B
            ptr[3] = 255; // A
        }
        var ms = new MemoryStream();
        img.Save(ms, ImageFileType.Png);
        img.Dispose();
        ms.Position = 0;
        return ms;
    }

    // -------------------------------------------------------------------------
    // Example: Remove(key) fires OnDisposed on the previously returned ref
    // -------------------------------------------------------------------------

    [TestMethod]
    public void Example_Remove_FiresOnDisposed_OnPreviouslyReturnedRef()
    {
        var ctx = new MockContext();
        ctx.Initialize();
        using var repo = new TextureRepository(ctx);

        using var stream = CreateMinimalPngStream();
        var textureRef = repo.GetOrCreateFromStream("albedo", stream);

        bool fired = false;
        textureRef.OnDisposed += () => fired = true;

        repo.Remove("albedo");

        Assert.IsTrue(fired, "Remove(key) should fire OnDisposed on the previously returned ref.");
    }

    // -------------------------------------------------------------------------
    // Deferred mipmap generation + readiness tracking
    // -------------------------------------------------------------------------

    [TestMethod]
    public void MipmapGeneration_IsDeferred_AndDrainedOnProcess()
    {
        var ctx = new MockContext();
        ctx.Initialize();
        using var repo = new TextureRepository(ctx);

        // 4x4 single-level image → full mip chain (>1 level) requested, so generation is queued.
        using var image = Image.New2D(4, 4, 1, Format.RGBA_UN8);
        var texRef = repo.GetOrCreateFromImage("albedo", image, generateMipmaps: true);

        Assert.AreEqual(
            1,
            repo.PendingMipmapCount,
            "Mipmap generation must be queued for the render thread, not run inline."
        );

        var ready = repo.WhenMipmapReadyAsync(texRef.GetHandle());
        Assert.IsFalse(ready.IsCompleted, "Readiness task should be pending before processing.");

        // Simulates the engine's render-thread pass (Engine.BeginFrame).
        repo.ProcessPendingMipmapGeneration();

        Assert.AreEqual(0, repo.PendingMipmapCount, "Queue should be drained after processing.");
        Assert.IsTrue(ready.IsCompleted, "Readiness task should complete after processing.");
    }

    [TestMethod]
    public void WhenMipmapReadyAsync_ReturnsCompleted_ForUnscheduledHandle()
    {
        var ctx = new MockContext();
        ctx.Initialize();
        using var repo = new TextureRepository(ctx);

        // A handle that was never scheduled for mipmap generation is already "ready".
        Assert.IsTrue(repo.WhenMipmapReadyAsync(default).IsCompleted);
    }

    [TestMethod]
    public void ProcessPendingMipmapGeneration_AfterContextDisposed_StillCompletesReadiness()
    {
        var ctx = new MockContext();
        ctx.Initialize();
        using var repo = new TextureRepository(ctx);

        using var image = Image.New2D(4, 4, 1, Format.RGBA_UN8);
        var texRef = repo.GetOrCreateFromImage("albedo", image, generateMipmaps: true);
        var ready = repo.WhenMipmapReadyAsync(texRef.GetHandle());

        // Context disposed before the render-thread pass runs: queued work is discarded, but
        // awaiters must never hang.
        ctx.Dispose();
        repo.ProcessPendingMipmapGeneration();

        Assert.IsTrue(
            ready.IsCompleted,
            "Readiness tasks must complete even when the context is disposed."
        );
        Assert.AreEqual(0, repo.PendingMipmapCount);
    }

    // -------------------------------------------------------------------------
    // Property 4: Cache-hit GetOrCreateFromStreamAsync returns completed task
    // Feature: resource-ref-lifecycle, Property 4: For any key K already in cache,
    // GetOrCreateFromStreamAsync returns a Task<TextureRef> where IsCompleted == true.
    // Validates: Requirements 6.4
    // -------------------------------------------------------------------------

    [TestMethod]
    public void Property4_CacheHit_GetOrCreateFromStreamAsync_ReturnsCompletedTask()
    {
        Prop.ForAll(
                Arb.From(Gen.Elements("albedo", "normal", "roughness", "ao", "bump")),
                (string key) =>
                {
                    var ctx = new MockContext();
                    ctx.Initialize();
                    using var repo = new TextureRepository(ctx);

                    // Populate the cache synchronously
                    using var stream1 = CreateMinimalPngStream();
                    repo.GetOrCreateFromStream(key, stream1);

                    // Now call async — should be a cache hit and return a completed task
                    using var stream2 = CreateMinimalPngStream();
                    var task = repo.GetOrCreateFromStreamAsync(key, stream2);

                    return task.IsCompleted;
                }
            )
            .QuickCheckThrowOnFailure();
    }

    // -------------------------------------------------------------------------
    // Example: GetOrCreateFromFileAsync with missing file returns faulted task
    // -------------------------------------------------------------------------

    [TestMethod]
    public async Task Example_GetOrCreateFromFileAsync_MissingFile_ReturnsFaultedTask()
    {
        var ctx = new MockContext();
        ctx.Initialize();
        using var repo = new TextureRepository(ctx);

        var missingPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString() + ".png");

        // The method should throw FileNotFoundException (either synchronously or as a faulted task)
        bool gotFileNotFoundException = false;
        try
        {
            var task = repo.GetOrCreateFromFileAsync(missingPath);
            await task;
        }
        catch (FileNotFoundException)
        {
            gotFileNotFoundException = true;
        }

        Assert.IsTrue(
            gotFileNotFoundException,
            "GetOrCreateFromFileAsync with a missing file should result in FileNotFoundException."
        );
    }

    // -------------------------------------------------------------------------
    // Example: Ref stored in cache before async upload completes (TryGet returns true immediately)
    // -------------------------------------------------------------------------

    [TestMethod]
    public async Task Example_RefStoredInCache_BeforeAsyncUploadCompletes()
    {
        var ctx = new MockContext();
        ctx.Initialize();
        using var repo = new TextureRepository(ctx);

        using var stream = CreateMinimalPngStream();
        const string key = "async-key";

        // Start the async creation
        var task = repo.GetOrCreateFromStreamAsync(key, stream);

        // TryGet should return true immediately (ref stored before upload completes)
        bool foundInCache = repo.TryGet(key, out var entry);

        // Await the task to completion
        await task;

        Assert.IsTrue(
            foundInCache,
            "TryGet should return true immediately after GetOrCreateFromStreamAsync is called, before the task completes."
        );
        Assert.IsNotNull(entry, "Cache entry should not be null.");
    }

    // -------------------------------------------------------------------------
    // Failed uploads
    // -------------------------------------------------------------------------

    [TestMethod]
    [DataRow("stream")]
    [DataRow("file")]
    [DataRow("image")]
    public async Task GetOrCreateAsync_UploadFails_ThrowsAndIsNotCached(string source)
    {
        var ctx = new MockContext { TextureUploadResult = _ => ResultCode.OutOfMemory };
        ctx.Initialize();
        using var repo = new TextureRepository(ctx);
        using var stream = CreateMinimalPngStream();
        using var image = Image.New2D(4, 4, 1, Format.RGBA_UN8);
        var file = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(file, stream.ToArray());
            Task<TextureRef> Load()
            {
                stream.Position = 0;
                return source switch
                {
                    "stream" => repo.GetOrCreateFromStreamAsync("key", stream),
                    "file" => repo.GetOrCreateFromFileAsync(file),
                    _ => repo.GetOrCreateFromImageAsync("key", image),
                };
            }

            var exception = await Assert.ThrowsExactlyAsync<InvalidOperationException>(Load);
            StringAssert.Contains(exception.Message, nameof(ResultCode.OutOfMemory));
            Assert.AreEqual(0, repo.Count);
            Assert.AreEqual(0, repo.PendingMipmapCount);

            // The next attempt starts over instead of returning the failed texture
            ctx.TextureUploadResult = null;
            Assert.IsTrue((await Load()).Valid);
            Assert.AreEqual(1, repo.Count);
        }
        finally
        {
            File.Delete(file);
        }
    }

    // -------------------------------------------------------------------------
    // Concurrent requests for the same key
    // -------------------------------------------------------------------------

    /// <summary>
    /// Lets the first texture upload wait until the test releases it with a result.
    /// </summary>
    private sealed class BlockedUpload : IDisposable
    {
        private readonly ManualResetEventSlim _entered = new();
        private readonly ManualResetEventSlim _released = new();
        private ResultCode _result;
        private int _uploads;

        public int Uploads => Volatile.Read(ref _uploads);

        public BlockedUpload(MockContext context)
        {
            context.TextureUploadResult = _ =>
            {
                if (Interlocked.Increment(ref _uploads) > 1)
                    return ResultCode.Ok;
                _entered.Set();
                Assert.IsTrue(_released.Wait(TimeSpan.FromSeconds(30)));
                return _result;
            };
        }

        public void WaitUntilEntered() => Assert.IsTrue(_entered.Wait(TimeSpan.FromSeconds(30)));

        public void Release(ResultCode result)
        {
            _result = result;
            _released.Set();
        }

        public void Dispose()
        {
            _released.Set();
        }
    }

    [TestMethod]
    [DataRow(ResultCode.Ok)]
    [DataRow(ResultCode.OutOfMemory)]
    public async Task GetOrCreateAsync_ConcurrentRequests_ShareUploadAndResult(ResultCode uploadResult)
    {
        var ctx = new MockContext();
        ctx.Initialize();
        using var repo = new TextureRepository(ctx);
        using var upload = new BlockedUpload(ctx);
        using var image = Image.New2D(4, 4, 1, Format.RGBA_UN8);

        var first = Task.Run(() => repo.GetOrCreateFromImageAsync("key", image));
        upload.WaitUntilEntered();
        var second = repo.GetOrCreateFromImageAsync("key", image);
        Assert.IsFalse(second.IsCompleted, "The second request must wait for the upload.");
        upload.Release(uploadResult);

        if (uploadResult == ResultCode.Ok)
        {
            Assert.AreSame(await first, await second);
            Assert.AreEqual(1, repo.Count);
        }
        else
        {
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => first);
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => second);
            Assert.AreEqual(0, repo.Count);
        }
        Assert.AreEqual(1, upload.Uploads);
    }

    [TestMethod]
    [DataRow(false, ResultCode.Ok)]
    [DataRow(true, ResultCode.Ok)]
    [DataRow(true, ResultCode.OutOfMemory)]
    public async Task GetOrCreate_AnotherRequestWasFaster_ReturnsItsTexture(
        bool useAsync,
        ResultCode uploadResult
    )
    {
        var ctx = new MockContext();
        ctx.Initialize();
        using var repo = new TextureRepository(ctx);
        using var upload = new BlockedUpload(ctx);
        // Only images with layers and mip levels are uploaded after the texture was created
        using var image = Image.New2D(4, 4, 2, Format.RGBA_UN8, arraySize: 2);

        var slow = Task.Run(() =>
            useAsync
                ? repo.GetOrCreateFromImageAsync("key", image)
                : Task.FromResult(repo.GetOrCreateFromImage("key", image))
        );
        upload.WaitUntilEntered();
        var fast = repo.GetOrCreateFromImage("key", image);
        upload.Release(uploadResult);

        Assert.AreSame(fast, await slow);
        Assert.IsTrue(fast.Valid);
        Assert.IsTrue(repo.TryGet("key", out var entry));
        Assert.AreSame(fast, entry!.Ref);
    }

    [TestMethod]
    public async Task GetOrCreateAsync_RemovedTexture_IsLoadedAgain()
    {
        var ctx = new MockContext();
        ctx.Initialize();
        using var repo = new TextureRepository(ctx);
        using var image = Image.New2D(4, 4, 1, Format.RGBA_UN8);

        var first = await repo.GetOrCreateFromImageAsync("key", image);
        Assert.IsTrue(repo.Remove("key"));
        var second = await repo.GetOrCreateFromImageAsync("key", image);

        Assert.AreNotSame(first, second);
        Assert.IsTrue(second.Valid);
    }
}
