using HelixToolkit.Nex.Graphics;

namespace HelixToolkit.Nex.Textures;

/// <summary>
/// Static utility for creating GPU <see cref="TextureResource"/> objects from CPU-side <see cref="Image"/> data.
/// </summary>
public static class TextureCreator
{
    // -------------------------------------------------------------------------
    // Synchronous path
    // -------------------------------------------------------------------------

    /// <summary>
    /// Creates a GPU texture from the given <see cref="Image"/>, uploading all pixel data synchronously.
    /// </summary>
    /// <param name="context">The graphics context used to create the texture.</param>
    /// <param name="image">The CPU-side image containing pixel data and description.</param>
    /// <param name="generateMipmaps">
    /// When <c>true</c> and the image contains only one mip level, the full mip chain is allocated
    /// and mipmaps are generated on the GPU immediately after upload. Has no effect if the image
    /// already contains multiple mip levels.
    /// </param>
    /// <param name="debugName">Optional debug name for the texture.</param>
    /// <param name="scheduleMipmapGeneration">
    /// Optional callback used to defer GPU mipmap generation instead of invoking
    /// <see cref="IContext.GenerateMipmap(in TextureHandle, out uint)"/> inline. When supplied and
    /// mipmap generation applies, the callback is invoked with the texture handle so the caller can
    /// queue the work to run on the render thread. When <c>null</c>, mipmaps are generated inline.
    /// </param>
    /// <returns>A <see cref="TextureResource"/> representing the created GPU texture.</returns>
    /// <exception cref="InvalidOperationException">
    /// Thrown when <paramref name="image"/>'s format is <see cref="Format.Invalid"/>, or when the
    /// texture cannot be created or uploaded.
    /// </exception>
    public static TextureResource CreateTexture(
        IContext context,
        Image image,
        bool generateMipmaps = false,
        string? debugName = null,
        Action<TextureHandle>? scheduleMipmapGeneration = null
    )
    {
        if (image.Description.Format == Format.Invalid)
            throw new InvalidOperationException(
                "Cannot create a GPU texture from an image with Format.Invalid"
            );

        // The initial data of a texture is ordered by mip level, then layer. An image is ordered by
        // layer, then mip level, so its layers are uploaded one by one when that makes a difference.
        bool uploadLayers = image.Description.ArraySize > 1 && image.Description.MipLevels > 1;
        var desc = BuildTextureDesc(
            image,
            includeData: !uploadLayers,
            generateMipmaps: generateMipmaps
        );
        // The mipmaps are generated below, so the context must not do it on the calling thread
        bool needsMipmaps = desc.GenerateMipmaps;
        desc.GenerateMipmaps = false;
        ThrowOnFailure(context.CreateTexture(desc, out var texture, debugName), "create");
        try
        {
            if (uploadLayers)
            {
                for (int layer = 0; layer < image.Description.ArraySize; layer++)
                {
                    var (range, data, size) = GetLayer(image, layer);
                    ThrowOnFailure(
                        context.Upload(texture.Handle, range, data, (size_t)size),
                        "upload"
                    );
                }
            }
            if (needsMipmaps)
            {
                // Defer generation to the render thread when a scheduler is provided; otherwise
                // generate inline (e.g. when called directly outside the engine render path).
                if (scheduleMipmapGeneration is not null)
                    scheduleMipmapGeneration(texture.Handle);
                else
                    context.GenerateMipmap(texture.Handle, out _);
            }
        }
        catch
        {
            texture.Dispose();
            throw;
        }
        return texture;
    }

    // CheckResult only logs in Release builds, which would return an unusable texture
    private static void ThrowOnFailure(ResultCode result, string operation)
    {
        if (result.HasError())
            throw new InvalidOperationException($"Failed to {operation} the texture: {result}");
    }

    /// <summary>
    /// Loads an image from a stream and creates a GPU texture synchronously.
    /// </summary>
    /// <param name="context">The graphics context.</param>
    /// <param name="stream">The stream containing image data.</param>
    /// <param name="generateMipmaps">
    /// When <c>true</c> and the image contains only one mip level, the full mip chain is allocated
    /// and mipmaps are generated on the GPU immediately after upload.
    /// </param>
    /// <param name="debugName">Optional debug name for the texture.</param>
    /// <param name="scheduleMipmapGeneration">
    /// Optional callback used to defer GPU mipmap generation to the render thread. See
    /// <see cref="CreateTexture"/> for details.
    /// </param>
    /// <returns>A <see cref="TextureResource"/> representing the created GPU texture.</returns>
    /// <exception cref="InvalidOperationException">Thrown if the stream cannot be decoded into an image.</exception>
    public static TextureResource CreateTextureFromStream(
        IContext context,
        Stream stream,
        bool generateMipmaps = false,
        string? debugName = null,
        Action<TextureHandle>? scheduleMipmapGeneration = null
    )
    {
        var image =
            Image.Load(stream)
            ?? throw new InvalidOperationException(
                "Failed to load image from stream: no registered loader could decode the data"
            );
        using (image)
        {
            return CreateTexture(context, image, generateMipmaps, debugName, scheduleMipmapGeneration);
        }
    }

    // -------------------------------------------------------------------------
    // Async upload path
    // -------------------------------------------------------------------------

    /// <summary>
    /// Creates a GPU texture from the given <see cref="Image"/> using an asynchronous upload.
    /// The texture is created without initial data, then pixel data is uploaded via
    /// <see cref="IContext.UploadAsync{T}(in TextureHandle, TextureRangeDesc, T[], size_t)"/>.
    /// </summary>
    /// <param name="context">The graphics context.</param>
    /// <param name="image">The CPU-side image.</param>
    /// <param name="generateMipmaps">
    /// When <c>true</c> and the image contains only one mip level, the full mip chain is allocated
    /// and mipmaps are generated on the GPU after the upload completes.
    /// </param>
    /// <param name="debugName">Optional debug name for the texture.</param>
    /// <param name="scheduleMipmapGeneration">
    /// Optional callback used to defer GPU mipmap generation to the render thread instead of
    /// invoking <see cref="IContext.GenerateMipmap(in TextureHandle, out uint)"/> from the upload
    /// continuation. When supplied, the callback is invoked with the texture handle after the base
    /// upload completes successfully, and the returned handle completes with <see cref="ResultCode.Ok"/>
    /// once the mipmap work has been queued. When <c>null</c>, mipmaps are generated inline in the
    /// continuation.
    /// </param>
    /// <returns>
    /// An <see cref="AsyncUploadHandle{TextureHandle}"/> that completes when both the pixel upload
    /// and, if <paramref name="generateMipmaps"/> is <c>true</c>, mipmap generation have finished.
    /// When it fails, the texture is disposed and the returned texture handle is empty.
    /// </returns>
    /// <exception cref="InvalidOperationException">
    /// Thrown when <paramref name="image"/>'s format is <see cref="Format.Invalid"/>, or when the
    /// texture cannot be created.
    /// </exception>
    public static AsyncUploadHandle<TextureHandle> CreateTextureAsync(
        IContext context,
        Image image,
        bool generateMipmaps = false,
        string? debugName = null,
        Action<TextureHandle>? scheduleMipmapGeneration = null
    )
    {
        if (image is null)
            throw new InvalidOperationException(
                "Cannot create a GPU texture: the source image is null."
            );

        if (image.Description.Format == Format.Invalid)
            throw new InvalidOperationException(
                "Cannot create a GPU texture from an image with Format.Invalid"
            );

        // Create texture without initial data
        var desc = BuildTextureDesc(image, includeData: false, generateMipmaps: generateMipmaps);
        ThrowOnFailure(context.CreateTexture(desc, out var texture, debugName), "create");

        var uploadHandle = UploadOrDispose(
            context,
            image,
            texture,
            desc.GenerateMipmaps,
            scheduleMipmapGeneration
        );
        // The caller only gets the handle, so a texture that failed to upload is disposed here
        if (!uploadHandle.IsCompleted)
        {
            var checkedHandle = new AsyncUploadHandle<TextureHandle>();
            uploadHandle.Task.ContinueWith(
                t =>
                {
                    var (result, handle) = DisposeOnFailure(t.Result.Result, texture);
                    checkedHandle.Complete(result, handle);
                },
                TaskScheduler.Default
            );
            return checkedHandle;
        }
        if (uploadHandle.Result == ResultCode.Ok)
        {
            return uploadHandle;
        }
        var (failure, noHandle) = DisposeOnFailure(uploadHandle.Result, texture);
        return AsyncUploadHandle<TextureHandle>.CreateCompleted(failure, noHandle);
    }

    /// <summary>
    /// Creates a GPU texture from the given <see cref="Image"/> and returns both the
    /// <see cref="TextureResource"/> and an <see cref="AsyncUploadHandle{TextureHandle}"/> for async pixel upload.
    /// The texture is allocated synchronously; pixel data is uploaded asynchronously.
    /// </summary>
    /// <param name="context">The graphics context.</param>
    /// <param name="image">The CPU-side image.</param>
    /// <param name="generateMipmaps">
    /// When <c>true</c> and the image contains only one mip level, the full mip chain is allocated
    /// and mipmaps are generated on the GPU after the upload completes.
    /// </param>
    /// <param name="debugName">Optional debug name for the texture.</param>
    /// <returns>
    /// A tuple of a <see cref="ResultCode"/> indicating whether GPU allocation succeeded, the
    /// <see cref="TextureResource"/> (GPU memory allocated synchronously) and an
    /// <see cref="AsyncUploadHandle{TextureHandle}"/> that completes when both the pixel upload
    /// and, if <paramref name="generateMipmaps"/> is <c>true</c>, mipmap generation have finished.
    /// When the result is not <see cref="ResultCode.Ok"/>, the texture resource is
    /// <see cref="TextureResource.Null"/> and the upload handle is <c>null</c>; any partially
    /// allocated GPU memory has been released.
    /// </returns>
    /// <exception cref="InvalidOperationException">
    /// Thrown when <paramref name="image"/> is <c>null</c> or its format is <see cref="Format.Invalid"/>.
    /// </exception>
    public static (
        ResultCode result,
        TextureResource resource,
        AsyncUploadHandle<TextureHandle> uploadHandle
    ) CreateTextureAsyncWithResource(
        IContext context,
        Image image,
        bool generateMipmaps = false,
        string? debugName = null,
        Action<TextureHandle>? scheduleMipmapGeneration = null
    )
    {
        if (image is null)
            throw new InvalidOperationException(
                "Cannot create a GPU texture: the source image is null."
            );

        if (image.Description.Format == Format.Invalid)
            throw new InvalidOperationException(
                "Cannot create a GPU texture from an image with Format.Invalid"
            );

        // Reject invalid dimensions and mip counts before any GPU allocation. (Req 1.5, 5.3)
        var imageDesc = image.Description;
        if (imageDesc.Width < 1 || imageDesc.Height < 1 || imageDesc.MipLevels < 1)
        {
            return (ResultCode.ArgumentError, TextureResource.Null, null!);
        }

        // Consistency guard: the resolved mip-level count must match the Full_Mip_Chain formula
        // when mipmap generation applies. ResolveMipLevelCount is the single source of truth, so
        // this should never diverge under normal operation; on a mismatch, abort before any GPU
        // allocation and surface a mip-level-count-mismatch result. (Req 7.4)
        bool generatesMipChain = NeedsMipmapGeneration(imageDesc, generateMipmaps);
        if (generatesMipChain)
        {
            uint resolvedMipLevels = ResolveMipLevelCount(imageDesc, generateMipmaps);
            uint formulaMipLevels = (uint)PitchCalculator.CountMips(
                imageDesc.Width,
                imageDesc.Height,
                imageDesc.Depth
            );
            if (resolvedMipLevels != formulaMipLevels)
            {
                return (ResultCode.InvalidState, TextureResource.Null, null!);
            }
        }

        // Create texture without initial data (synchronous GPU memory allocation)
        var desc = BuildTextureDesc(image, includeData: false, generateMipmaps: generateMipmaps);
        var createResult = context.CreateTexture(desc, out var texture, debugName);
        if (createResult != ResultCode.Ok)
        {
            // Allocation failed: release any partially allocated GPU memory and surface the
            // failure code without returning a resource or upload handle. (Req 1.5, 5.3)
            texture?.Dispose();
            return (createResult, TextureResource.Null, null!);
        }

        var uploadHandle = UploadOrDispose(
            context,
            image,
            texture,
            desc.GenerateMipmaps,
            scheduleMipmapGeneration
        );
        return (ResultCode.Ok, texture, uploadHandle);
    }

    /// <summary>
    /// Loads an image from a stream and creates a GPU texture asynchronously.
    /// </summary>
    /// <param name="context">The graphics context.</param>
    /// <param name="stream">The stream containing image data.</param>
    /// <param name="generateMipmaps">
    /// When <c>true</c> and the image contains only one mip level, the full mip chain is allocated
    /// and mipmaps are generated on the GPU after the upload completes.
    /// </param>
    /// <param name="debugName">Optional debug name for the texture.</param>
    /// <param name="scheduleMipmapGeneration">
    /// Optional callback used to defer GPU mipmap generation to the render thread. See
    /// <see cref="CreateTextureAsync"/> for details.
    /// </param>
    /// <returns>An <see cref="AsyncUploadHandle{TextureHandle}"/> that completes when the upload finishes.</returns>
    public static AsyncUploadHandle<TextureHandle> CreateTextureFromStreamAsync(
        IContext context,
        Stream stream,
        bool generateMipmaps = false,
        string? debugName = null,
        Action<TextureHandle>? scheduleMipmapGeneration = null
    )
    {
        if (stream is null)
        {
            throw new InvalidOperationException(
                "Cannot create a GPU texture from a null stream."
            );
        }

        var image =
            Image.Load(stream)
            ?? throw new InvalidOperationException(
                "Failed to load image from stream: no registered loader could decode the data"
            );
        // Note: image is disposed after the async upload is initiated.
        // The pixel data is copied into managed arrays in CreateTextureAsync before disposal.
        using (image)
        {
            return CreateTextureAsync(context, image, generateMipmaps, debugName, scheduleMipmapGeneration);
        }
    }

    // -------------------------------------------------------------------------
    // Private helpers
    // -------------------------------------------------------------------------

    /// <summary>
    /// Returns a new <see cref="AsyncUploadHandle{TextureHandle}"/> that completes only after
    /// <paramref name="uploadHandle"/> finishes <em>and</em> mipmap generation has been submitted
    /// (or queued, when <paramref name="scheduleMipmapGeneration"/> is supplied).
    /// </summary>
    private static AsyncUploadHandle<TextureHandle> ChainMipmapGeneration(
        IContext context,
        AsyncUploadHandle<TextureHandle> uploadHandle,
        TextureHandle handle,
        Action<TextureHandle>? scheduleMipmapGeneration = null
    )
    {
        var chainedHandle = new AsyncUploadHandle<TextureHandle>();
        uploadHandle.Task.ContinueWith(
            t =>
            {
                if (!t.IsCompletedSuccessfully)
                {
                    // Upload task faulted/cancelled before producing a result. (Req 4.4)
                    chainedHandle.Complete(ResultCode.RuntimeError, handle);
                    return;
                }

                var (uploadResult, uploadedHandle) = t.Result;
                if (uploadResult != ResultCode.Ok)
                {
                    // Base upload failed: skip mip-gen, propagate the upload code, no valid handle. (Req 2.3, 2.4, 3.5, 4.2)
                    chainedHandle.Complete(uploadResult, default);
                    return;
                }

                try
                {
                    // (Req 2.1) only after Ok upload. When a scheduler is supplied, defer the GPU
                    // mipmap generation to the render thread instead of calling GenerateMipmap from
                    // this thread-pool continuation (where immediate command-buffer submission is
                    // unsafe relative to the render thread).
                    if (scheduleMipmapGeneration is not null)
                        scheduleMipmapGeneration(uploadedHandle);
                    else
                        context.GenerateMipmap(uploadedHandle, out _);
                    chainedHandle.Complete(ResultCode.Ok, uploadedHandle); // (Req 3.3, 4.1)
                }
                catch
                {
                    chainedHandle.Complete(ResultCode.RuntimeError, uploadedHandle); // (Req 3.6, 4.3)
                }
            },
            TaskScheduler.Default
        );
        return chainedHandle;
    }

    /// <summary>
    /// Resolves the number of mip levels to allocate for a texture.
    /// </summary>
    /// <param name="desc">The source image description.</param>
    /// <param name="generateMipmaps">Whether automatic mipmap generation was requested.</param>
    /// <returns>
    /// The full mip chain count (<c>PitchCalculator.CountMips(width, height, depth)</c>, equal to
    /// <c>1 + floor(log2(max(width, height, depth)))</c>) when mipmaps are generated, see
    /// <see cref="NeedsMipmapGeneration"/>; otherwise the source mip-level count.
    /// </returns>
    internal static uint ResolveMipLevelCount(in ImageDescription desc, bool generateMipmaps)
    {
        return NeedsMipmapGeneration(desc, generateMipmaps)
            ? (uint)PitchCalculator.CountMips(desc.Width, desc.Height, desc.Depth)
            : (uint)desc.MipLevels;
    }

    /// <summary>
    /// Whether mipmaps are generated: they were requested and the source has a single mip level.
    /// Compressed images are excluded because the GPU cannot generate their mipmaps, which would leave
    /// the additional mip levels uninitialized.
    /// </summary>
    private static bool NeedsMipmapGeneration(in ImageDescription desc, bool generateMipmaps) =>
        generateMipmaps && desc.MipLevels == 1 && !desc.Format.IsCompressedFormat();

    /// <summary>
    /// Gets the data of an array layer, which contains all of its mip levels.
    /// </summary>
    private static (TextureRangeDesc Range, nint Data, int Size) GetLayer(Image image, int layer)
    {
        var desc = image.Description;
        // All layers have the same layout and follow each other without gaps
        int size = image.TotalSizeInBytes / desc.ArraySize;
        var range = new TextureRangeDesc
        {
            Layer = (uint)layer,
            NumLayers = 1,
            MipLevel = 0,
            NumMipLevels = (uint)desc.MipLevels,
            Dimensions = new Dimensions((uint)desc.Width, (uint)desc.Height, (uint)desc.Depth),
        };
        return (range, image.DataPointer + ((nint)layer * size), size);
    }

    /// <summary>
    /// Starts the upload of all layers, followed by the mipmap generation. The texture is disposed when
    /// the upload cannot be started, for example because there is not enough memory.
    /// </summary>
    private static AsyncUploadHandle<TextureHandle> UploadOrDispose(
        IContext context,
        Image image,
        TextureResource texture,
        bool generateMipmaps,
        Action<TextureHandle>? scheduleMipmapGeneration
    )
    {
        try
        {
            var uploadHandle = UploadLayersAsync(context, image, texture.Handle);
            return generateMipmaps
                ? ChainMipmapGeneration(
                    context,
                    uploadHandle,
                    texture.Handle,
                    scheduleMipmapGeneration
                )
                : uploadHandle;
        }
        catch
        {
            texture.Dispose();
            throw;
        }
    }

    private static (ResultCode Result, TextureHandle Handle) DisposeOnFailure(
        ResultCode result,
        TextureResource texture
    )
    {
        if (result == ResultCode.Ok)
        {
            return (result, texture.Handle);
        }
        texture.Dispose();
        return (result, default);
    }

    /// <summary>
    /// Uploads every array layer with a request of its own. A volume is a single request. The returned
    /// handle completes after all of them, with the result of the first one that failed.
    /// </summary>
    private static AsyncUploadHandle<TextureHandle> UploadLayersAsync(
        IContext context,
        Image image,
        TextureHandle handle
    )
    {
        var uploads = new Task<(ResultCode Result, TextureHandle Handle)>[
            image.Description.ArraySize
        ];
        for (int layer = 0; layer < image.Description.ArraySize; layer++)
        {
            var (range, data, size) = GetLayer(image, layer);
            // The image can be disposed before the upload runs
            var pixelData = new byte[size];
            System.Runtime.InteropServices.Marshal.Copy(data, pixelData, 0, size);
            var upload = context.UploadAsync<byte>(in handle, range, pixelData, (size_t)size);
            if (uploads.Length == 1)
            {
                return upload;
            }
            uploads[layer] = upload.Task;
        }

        var combined = new AsyncUploadHandle<TextureHandle>();
        Task.WhenAll(uploads)
            .ContinueWith(
                t =>
                {
                    var result = t.IsCompletedSuccessfully
                        ? t.Result.Select(r => r.Result)
                            .FirstOrDefault(r => r != ResultCode.Ok, ResultCode.Ok)
                        : ResultCode.RuntimeError;
                    combined.Complete(result, handle);
                },
                TaskScheduler.Default
            );
        return combined;
    }

    private static TextureDesc BuildTextureDesc(
        Image image,
        bool includeData,
        bool generateMipmaps = false
    )
    {
        var desc = image.Description;
        bool needsGenerate = NeedsMipmapGeneration(desc, generateMipmaps);
        uint mipLevels = ResolveMipLevelCount(desc, generateMipmaps);
        var type = MapDimension(desc.Dimension);
        return new TextureDesc
        {
            Type = type,
            Format = desc.Format,
            Dimensions = new Dimensions((uint)desc.Width, (uint)desc.Height, (uint)desc.Depth),
            NumLayers = type == TextureType.TextureCube ? (uint)desc.ArraySize / 6 : (uint)desc.ArraySize,
            NumMipLevels = mipLevels,
            Usage = TextureUsageBits.Sampled,
            Storage = StorageType.Device,
            Data = includeData ? image.DataPointer : IntPtr.Zero,
            DataSize = includeData ? (size_t)image.TotalSizeInBytes : 0,
            DataNumMipLevels = includeData ? (uint)desc.MipLevels : 1,
            GenerateMipmaps = needsGenerate,
        };
    }

    private static TextureType MapDimension(TextureDimension dimension) =>
        dimension switch
        {
            TextureDimension.Texture2D => TextureType.Texture2D,
            TextureDimension.Texture3D => TextureType.Texture3D,
            TextureDimension.TextureCube => TextureType.TextureCube,
            _ => throw new InvalidOperationException($"Unsupported texture dimension: {dimension}"),
        };
}
