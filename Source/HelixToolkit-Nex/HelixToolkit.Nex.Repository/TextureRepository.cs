using System.Collections.Concurrent;
using HelixToolkit.Nex.Textures;

namespace HelixToolkit.Nex.Repository;

/// <summary>
/// Represents a cache entry for a GPU texture resource.
/// </summary>
public sealed class TextureCacheEntry : CacheEntry<TextureRef>
{
    /// <summary>The canonical TextureRef for this cache entry.</summary>
    public TextureRef Ref => Resource;
}

/// <summary>
/// Thread-safe repository for caching GPU texture resources.
/// </summary>
public sealed class TextureRepository
    : Repository<string, TextureCacheEntry, TextureRef>,
        ITextureRepository
{
    private readonly IContext _context;

    /// <summary>
    /// Pending GPU mipmap-generation requests. Enqueued from the (possibly background)
    /// texture-creation paths and drained on the render thread by
    /// <see cref="ProcessPendingMipmapGeneration"/>. <see cref="IContext.GenerateMipmap(in TextureHandle, out uint)"/>
    /// performs an immediate command-buffer submission and must only be invoked on the render thread.
    /// Each entry carries a completion source that is signalled once generation has run (or been
    /// discarded), enabling callers to await GPU readiness via <see cref="WhenMipmapReadyAsync"/>.
    /// </summary>
    private readonly ConcurrentQueue<PendingMipmap> _pendingMipmaps = new();

    /// <summary>
    /// Maps a texture handle awaiting mipmap generation to the task that completes when generation
    /// has run. Entries are removed once drained, so a missing handle means "already ready".
    /// </summary>
    private readonly ConcurrentDictionary<TextureHandle, Task> _mipmapReady = new();

    /// <summary>
    /// The asynchronous requests that have not finished yet, by cache key.
    /// </summary>
    private readonly ConcurrentDictionary<string, Task<TextureRef>> _pendingRequests = new();

    private readonly record struct PendingMipmap(
        TextureHandle Handle,
        TaskCompletionSource Completion
    );

    public TextureRepository(IContext context, int maxEntries = 0, TimeSpan? expirationTime = null)
        : base(maxEntries, expirationTime)
    {
        _context = context;
    }

    /// <summary>
    /// Number of texture handles awaiting GPU mipmap generation on the render thread.
    /// </summary>
    public int PendingMipmapCount => _pendingMipmaps.Count;

    /// <summary>
    /// Enqueues a texture handle for deferred GPU mipmap generation. Thread-safe; the actual
    /// generation runs later on the render thread via <see cref="ProcessPendingMipmapGeneration"/>.
    /// </summary>
    private void ScheduleMipmapGeneration(TextureHandle handle)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Record the readiness task before enqueuing so a concurrent drain always finds it.
        _mipmapReady[handle] = tcs.Task;
        _pendingMipmaps.Enqueue(new PendingMipmap(handle, tcs));
    }

    /// <inheritdoc/>
    public Task WhenMipmapReadyAsync(TextureHandle handle) =>
        _mipmapReady.TryGetValue(handle, out var task) ? task : Task.CompletedTask;

    /// <inheritdoc/>
    public void ProcessPendingMipmapGeneration()
    {
        // Must be called on the engine render thread. IContext.GenerateMipmap acquires and submits
        // an immediate command buffer, so it cannot run from the background upload continuations.
        while (_pendingMipmaps.TryDequeue(out var pending))
        {
            try
            {
                // Skip generation if the context is gone or the handle is invalid, but still
                // signal completion so awaiters never hang.
                if (!_context.IsDisposed && !pending.Handle.Empty)
                {
                    _context.GenerateMipmap(pending.Handle, out _);
                }
            }
            finally
            {
                _mipmapReady.TryRemove(pending.Handle, out _);
                pending.Completion.TrySetResult();
            }
        }
    }

    public static string NormalizeFilePath(string filePath) =>
        Path.GetFullPath(filePath).ToLowerInvariant();

    public TextureRef GetOrCreateFromStream(
        string name,
        Stream stream,
        bool generateMipmaps = true,
        string? debugName = null
    )
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(stream);
        ObjectDisposedException.ThrowIf(_context.IsDisposed, this);

        if (TryGet(name, out var cached))
            return cached!.Ref;

        var texture = TextureCreator.CreateTextureFromStream(
            _context,
            stream,
            generateMipmaps,
            debugName: debugName ?? name,
            scheduleMipmapGeneration: ScheduleMipmapGeneration
        );
        return StoreEntry(name, texture, debugName ?? name);
    }

    public TextureRef GetOrCreateFromFile(
        string filePath,
        bool generateMipmaps = true,
        string? debugName = null
    )
    {
        ArgumentException.ThrowIfNullOrEmpty(filePath);
        ObjectDisposedException.ThrowIf(_context.IsDisposed, this);

        var cacheKey = NormalizeFilePath(filePath);

        if (TryGet(cacheKey, out var cached))
            return cached!.Ref;

        if (!File.Exists(filePath))
            throw new FileNotFoundException($"Texture file not found: '{filePath}'", filePath);

        using var stream = File.OpenRead(filePath);
        var resolvedDebugName = debugName ?? Path.GetFileName(filePath);
        var texture = TextureCreator.CreateTextureFromStream(
            _context,
            stream,
            generateMipmaps,
            debugName: resolvedDebugName,
            scheduleMipmapGeneration: ScheduleMipmapGeneration
        );
        return StoreEntry(cacheKey, texture, resolvedDebugName);
    }

    public TextureRef GetOrCreateFromImage(string name, Image image, bool generateMipmaps = true)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ObjectDisposedException.ThrowIf(_context.IsDisposed, this);

        if (TryGet(name, out var cached))
            return cached!.Ref;

        var texture = TextureCreator.CreateTexture(
            _context,
            image,
            generateMipmaps,
            debugName: name,
            scheduleMipmapGeneration: ScheduleMipmapGeneration
        );
        return StoreEntry(name, texture, name);
    }

    public TextureRef GetOrCreateCubeFromImages(
        string name,
        IReadOnlyList<Image> faces,
        bool generateMipmaps = true
    )
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(faces);
        ObjectDisposedException.ThrowIf(_context.IsDisposed, this);

        if (TryGet(name, out var cached))
            return cached!.Ref;

        // Image.NewCube validates the six faces and assembles them into a single cube image
        // that owns its buffer; dispose it once the synchronous upload has copied the data.
        using var cube = Image.NewCube(faces);
        var texture = TextureCreator.CreateTexture(
            _context,
            cube,
            generateMipmaps,
            debugName: name,
            scheduleMipmapGeneration: ScheduleMipmapGeneration
        );
        return StoreEntry(name, texture, name);
    }

    public TextureRef GetOrCreateCubeFromFiles(
        IReadOnlyList<string> filePaths,
        bool generateMipmaps = true,
        string? debugName = null
    )
    {
        ArgumentNullException.ThrowIfNull(filePaths);
        ObjectDisposedException.ThrowIf(_context.IsDisposed, this);

        if (filePaths.Count != 6)
        {
            throw new ArgumentException(
                $"A cubemap requires exactly 6 face files, but {filePaths.Count} were provided.",
                nameof(filePaths)
            );
        }

        // Deterministic composite cache key so repeated calls with the same six faces hit the cache.
        var cacheKey = string.Join("|", filePaths.Select(NormalizeFilePath));
        if (TryGet(cacheKey, out var cached))
            return cached!.Ref;

        var faces = new Image[6];
        try
        {
            for (var i = 0; i < 6; ++i)
            {
                var path = filePaths[i];
                ArgumentException.ThrowIfNullOrEmpty(path, $"{nameof(filePaths)}[{i}]");
                if (!File.Exists(path))
                    throw new FileNotFoundException($"Cube face file not found: '{path}'", path);

                faces[i] =
                    Image.Load(path)
                    ?? throw new InvalidOperationException(
                        $"Failed to decode cube face image: '{path}'"
                    );
            }

            var resolvedDebugName = debugName ?? "Cubemap";
            using var cube = Image.NewCube(faces);
            var texture = TextureCreator.CreateTexture(
                _context,
                cube,
                generateMipmaps,
                debugName: resolvedDebugName,
                scheduleMipmapGeneration: ScheduleMipmapGeneration
            );
            return StoreEntry(cacheKey, texture, resolvedDebugName);
        }
        finally
        {
            foreach (var face in faces)
                face?.Dispose();
        }
    }

    public async Task<TextureRef> GetOrCreateFromStreamAsync(
        string name,
        Stream stream,
        bool generateMipmaps = true,
        string? debugName = null
    )
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(stream);
        ObjectDisposedException.ThrowIf(_context.IsDisposed, this);

        return await ShareRequestAsync(
            name,
            async () =>
            {
                var image =
                    Image.Load(stream)
                    ?? throw new InvalidOperationException("Failed to load image from stream");

                using (image)
                {
                    return await CreateAsync(name, image, generateMipmaps, debugName ?? name);
                }
            }
        );
    }

    public async Task<TextureRef> GetOrCreateFromFileAsync(
        string filePath,
        bool generateMipmaps = true,
        string? debugName = null
    )
    {
        ArgumentException.ThrowIfNullOrEmpty(filePath);
        ObjectDisposedException.ThrowIf(_context.IsDisposed, this);

        var cacheKey = NormalizeFilePath(filePath);

        return await ShareRequestAsync(
            cacheKey,
            async () =>
            {
                if (!File.Exists(filePath))
                    throw new FileNotFoundException($"Texture file not found: '{filePath}'", filePath);

                using var stream = File.OpenRead(filePath);
                var resolvedDebugName = debugName ?? Path.GetFileName(filePath);
                var image =
                    Image.Load(stream)
                    ?? throw new InvalidOperationException("Failed to load image from file");

                using (image)
                {
                    return await CreateAsync(cacheKey, image, generateMipmaps, resolvedDebugName);
                }
            }
        );
    }

    public async Task<TextureRef> GetOrCreateFromImageAsync(
        string name,
        Image image,
        bool generateMipmaps = true
    )
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ObjectDisposedException.ThrowIf(_context.IsDisposed, this);

        return await ShareRequestAsync(
            name,
            () => CreateAsync(name, image, generateMipmaps, name)
        );
    }

    /// <summary>
    /// Returns the cached texture, or creates it. Requests for a texture that is still being created
    /// wait for it and get the same result.
    /// </summary>
    private async Task<TextureRef> ShareRequestAsync(string cacheKey, Func<Task<TextureRef>> create)
    {
        var completion = new TaskCompletionSource<TextureRef>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        while (true)
        {
            var pending = _pendingRequests.GetOrAdd(cacheKey, completion.Task);
            if (pending == completion.Task)
                break;
            var shared = await pending;
            // Start over when the texture was removed in the meantime
            if (shared.Valid)
                return shared;
        }

        try
        {
            var textureRef = TryGet(cacheKey, out var cached) ? cached!.Ref : await create();
            _pendingRequests.TryRemove(cacheKey, out _);
            completion.SetResult(textureRef);
            return textureRef;
        }
        catch (Exception ex)
        {
            _pendingRequests.TryRemove(cacheKey, out _);
            completion.SetException(ex);
            // There may be no other request that observes the exception
            _ = completion.Task.Exception;
            throw;
        }
    }

    /// <summary>
    /// Creates and caches a texture, and waits for its upload. The texture is cached before the upload
    /// completes, and removed again when the upload fails.
    /// </summary>
    private async Task<TextureRef> CreateAsync(
        string cacheKey,
        Image image,
        bool generateMipmaps,
        string debugName
    )
    {
        var (result, textureResource, uploadHandle) = TextureCreator.CreateTextureAsyncWithResource(
            _context,
            image,
            generateMipmaps,
            debugName: debugName,
            scheduleMipmapGeneration: ScheduleMipmapGeneration
        );
        if (result != ResultCode.Ok)
            throw new InvalidOperationException(
                $"Failed to create GPU texture '{debugName}': {result}"
            );

        var own = NewEntry(cacheKey, textureResource, debugName);
        var entry = GetOrSet(cacheKey, own);
        var (uploadResult, _) = await uploadHandle;
        if (entry != own)
        {
            // A synchronous request was faster. The upload has to finish before the disposal.
            own.Ref.DisposeResource();
            return entry.Ref;
        }
        if (uploadResult == ResultCode.Ok)
            return own.Ref;

        // Another thread that removes the entry also disposes it
        if (TryRemoveFromCache(cacheKey, own))
            DisposeEntry(own);
        throw new InvalidOperationException(
            $"Failed to upload GPU texture '{debugName}': {uploadResult}"
        );
    }

    public bool Remove(string key)
    {
        if (TryRemoveFromCache(key, out var removed) && removed is not null)
        {
            DisposeEntry(removed);
            return true;
        }
        return false;
    }

    protected override void AddResourceReference(TextureRef resource) { }

    protected override void DisposeEntry(TextureCacheEntry entry)
    {
        entry.Ref.DisposeResource();
    }

    /// <summary>
    /// Caches a texture. When another request was faster, its texture is returned instead and
    /// <paramref name="texture"/> is disposed.
    /// </summary>
    private TextureRef StoreEntry(string cacheKey, TextureResource texture, string debugName)
    {
        var own = NewEntry(cacheKey, texture, debugName);
        var entry = GetOrSet(cacheKey, own);
        if (entry != own)
            own.Ref.DisposeResource();
        return entry.Ref;
    }

    private TextureCacheEntry NewEntry(string cacheKey, TextureResource texture, string debugName)
    {
        HxDebug.Assert(texture.Valid, "Texture resource is not valid after creation.");
        return new TextureCacheEntry
        {
            Resource = new TextureRef(cacheKey, this, texture),
            SourceHash = cacheKey,
            DebugName = debugName,
            AccessCount = 1,
        };
    }
}
