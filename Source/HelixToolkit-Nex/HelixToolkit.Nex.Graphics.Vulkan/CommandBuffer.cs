namespace HelixToolkit.Nex.Graphics.Vulkan;

/// <summary>
/// Internal Vulkan implementation of the <see cref="ICommandBuffer"/> interface.
/// </summary>
/// <param name="context">The Vulkan context that owns this command buffer.</param>
/// <remarks>
/// This class wraps a Vulkan command buffer and provides a high-level API for recording GPU commands.
/// It manages state tracking, resource transitions, and validation for rendering and compute operations.
/// </remarks>
internal sealed class CommandBuffer : ICommandBuffer, IDisposable
{
    private static readonly ILogger _logger = LogManager.Create<CommandBuffer>();
    private static readonly bool[] _colorWritesAll = new bool[Constants.MAX_COLOR_ATTACHMENTS];

    static CommandBuffer()
    {
        for (var i = 0; i < _colorWritesAll.Length; ++i)
        {
            _colorWritesAll[i] = true;
        }
    }

    private readonly VulkanContext _ctx;
    private readonly ImageLayoutRollbackTracker _imageLayoutTracker = new();
    private InputAttachment _inputAttachments = new();
    public uint DrawCallCount { private set; get; } = 0;
    public uint DispatchCallCount { private set; get; } = 0;
    public bool IsAvailable => CmdBuffer == VkCommandBuffer.Null;
    public bool IsEncoding { private set; get; }

    /// <inheritdoc/>
    public IContext Context => _ctx;
    private readonly VkCommandPool _commandPool;
    private readonly VkCommandBuffer _cmdBufAllocated;
    public SubmitHandle Handle;
    public VkFence Fence { get; }
    public VkSemaphore Semaphore { get; }

    private bool _disposedValue;

    /// <summary>
    /// Gets a value indicating whether this is a secondary command buffer.
    /// </summary>
    public bool IsSecondary { get; }

    /// <summary>
    /// Gets the native Vulkan command buffer handle.
    /// </summary>
    public VkCommandBuffer CmdBuffer { private set; get; } = VkCommandBuffer.Null;

    /// <summary>
    /// Gets the currently bound framebuffer.
    /// </summary>
    public Framebuffer Framebuffer { get; private set; } = Framebuffer.Null;

    /// <summary>
    /// Gets or sets the last submit handle for this command buffer.
    /// </summary>
    public SubmitHandle LastSubmitHandle { set; get; } = SubmitHandle.Null;

    /// <summary>
    /// Gets the last Vulkan pipeline that was bound to this command buffer.
    /// </summary>
    public VkPipeline LastPipelineBound { get; private set; } = VkPipeline.Null;

    /// <summary>
    /// Gets a value indicating whether a rendering pass is currently active.
    /// </summary>
    public bool IsRendering { get; private set; } = false;

    /// <summary>
    /// Gets the view mask for multiview rendering.
    /// </summary>
    public uint32_t ViewMask { private set; get; } = 0;

    /// <summary>
    /// Gets the currently bound graphics render pipeline.
    /// </summary>
    public RenderPipelineHandle CurrentPipelineGraphics { get; private set; } =
        RenderPipelineHandle.Null;

    /// <summary>
    /// Gets the currently bound compute pipeline.
    /// </summary>
    public ComputePipelineHandle CurrentPipelineCompute { get; private set; } =
        ComputePipelineHandle.Null;

    public CommandBuffer(
        VulkanContext context,
        bool isSecondary,
        uint32_t index,
        in VkCommandPool commandPool,
        uint32_t queueFamilyIndex
    )
    {
        _ctx = context;
        Handle = new()
        {
            BufferIndex = (uint16_t)index,
            QueueFamilyIndex = (uint16_t)queueFamilyIndex
        };
        IsSecondary = isSecondary;
        _commandPool = commandPool;
        Fence = _ctx.CreateFence($"CmdFence_{index}");
        Semaphore = _ctx.CreateSemaphore($"CmdSemaphore_{index}");
        unsafe
        {
            VkCommandBufferAllocateInfo ai = new()
            {
                commandPool = commandPool,
                level = isSecondary
                    ? VK.VK_COMMAND_BUFFER_LEVEL_SECONDARY
                    : VK.VK_COMMAND_BUFFER_LEVEL_PRIMARY,
                commandBufferCount = 1,
            };
            VkCommandBuffer cmdBuf = VkCommandBuffer.Null;
            _ctx.DeviceApi.vkAllocateCommandBuffers(&ai, &cmdBuf);
            _cmdBufAllocated = cmdBuf;
        }
    }

    public bool BeginEncoding()
    {
        if (IsEncoding || CmdBuffer != VkCommandBuffer.Null)
        {
            throw new InvalidOperationException("Command buffer is already acquired.");
        }
        IsEncoding = true;
        CmdBuffer = _cmdBufAllocated;
        ResetStates();
        unsafe
        {
            VkCommandBufferBeginInfo bi = new()
            {
                flags = VK.VK_COMMAND_BUFFER_USAGE_ONE_TIME_SUBMIT_BIT,
            };
            if (IsSecondary)
            {
                // For now, we'll use a simplified inheritance info
                // In a full implementation, you'd need to pass the actual render pass and framebuffer
                VkCommandBufferInheritanceInfo inheritanceInfo = new()
                {
                    sType = VK.VK_STRUCTURE_TYPE_COMMAND_BUFFER_INHERITANCE_INFO,
                    pNext = null,
                    renderPass = VkRenderPass.Null, // Dynamic rendering doesn't use render pass objects
                    subpass = 0,
                    framebuffer = VkFramebuffer.Null,
                    occlusionQueryEnable = VkBool32.False,
                    queryFlags = 0,
                    pipelineStatistics = 0,
                };
                bi.flags |= VK.VK_COMMAND_BUFFER_USAGE_RENDER_PASS_CONTINUE_BIT;
                bi.pInheritanceInfo = &inheritanceInfo;
            }
            _ctx.DeviceApi.vkBeginCommandBuffer(CmdBuffer, &bi).CheckResult();
        }
        return true;
    }

    public bool EndEncoding()
    {
        if (!IsEncoding)
        {
            throw new InvalidOperationException("Command buffer is not acquired.");
        }
        IsEncoding = false;
        _ctx.DeviceApi.vkEndCommandBuffer(CmdBuffer).CheckResult();
        return true;
    }

    /// <summary>
    /// Leaves the encoding state without finishing the native command buffer, which may even be inside a
    /// render pass. It must be reset next.
    /// </summary>
    internal void AbortEncoding()
    {
        IsEncoding = false;
        IsRendering = false;
        Framebuffer = Framebuffer.Null;
    }

    public bool Reset()
    {
        if (IsEncoding)
        {
            throw new InvalidOperationException("Command buffer is currently acquired.");
        }
        _imageLayoutTracker.Commit();
        _ctx.DeviceApi.vkResetCommandBuffer(CmdBuffer, 0);
        CmdBuffer = VkCommandBuffer.Null;
        unsafe
        {
            var fence = Fence;
            _ctx.DeviceApi.vkResetFences(1, &fence).CheckResult();
        }
        return true;
    }

    /// <summary>
    /// Records <paramref name="image"/>'s current CPU-tracked layout before this command buffer
    /// mutates it, so a rejected queue submit can roll back the layout without leaving stale state.
    /// </summary>
    internal void RecordImageLayoutBeforeTransition(VulkanImage image) =>
        _imageLayoutTracker.RecordBeforeTransition(image);

    /// <summary>
    /// Restores the pre-recording <see cref="VulkanImage.ImageLayout"/> of every image whose layout
    /// was transitioned while encoding this command buffer.
    /// </summary>
    internal void RollbackImageLayouts() => _imageLayoutTracker.Rollback();

    /// <summary>
    /// Discards recorded rollback entries once the command buffer has been submitted to the queue.
    /// </summary>
    internal void CommitImageLayouts() => _imageLayoutTracker.Commit();

    /// <summary>
    /// Prepares a texture for use in a compute shader by transitioning it to the appropriate layout.
    /// </summary>
    /// <param name="handle">The texture handle.</param>
    /// <param name="dstStage">The destination pipeline stage (currently unused).</param>
    private void UseComputeTexture(in TextureHandle handle, VkPipelineStageFlags2 dstStage)
    {
        HxDebug.Assert(handle);
        var tex = _ctx.TexturesPool.Get(handle);
        HxDebug.Assert(
            tex != null,
            "Texture is null. Make sure the texture is created before using it in compute shader."
        );
        if (tex is null || !tex.Valid)
        {
            _logger.LogError(
                $"Texture {handle} is null or invalid. Make sure the texture is created before using it in compute shader."
            );
            return;
        }

        // (void)dstStage; // TODO: add extra dstStage

        if (!tex.IsStorageImage && !tex.IsSampledImage)
        {
            HxDebug.Assert(
                false,
                "Did you forget to specify TextureUsageBits::Storage or TextureUsageBits::Sampled on your texture?"
            );
            return;
        }

        RecordImageLayoutBeforeTransition(tex);
        tex.TransitionLayout(
            CmdBuffer,
            tex.IsStorageImage
                ? VK.VK_IMAGE_LAYOUT_GENERAL
                : VK.VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,
            new VkImageSubresourceRange(
                tex.GetImageAspectFlags(),
                0,
                VK.VK_REMAINING_MIP_LEVELS,
                0,
                VK.VK_REMAINING_ARRAY_LAYERS
            )
        );
    }

    /// <inheritdoc/>
    public unsafe void BeginRendering(RenderPass renderPass, Framebuffer fb, Dependencies deps)
    {
        HxDebug.Assert(!IsRendering);

        IsRendering = true;
        ViewMask = renderPass.ViewMask;
        TransitionToShaderReadOnly(deps.TextureSpan, ShaderStage.Vertex);
        Barrier(deps.BufferSpan, false);
        uint32_t numFbColorAttachments = fb.GetNumColorAttachments();
        uint32_t numPassColorAttachments = renderPass.GetNumColorAttachments();

        HxDebug.Assert(numPassColorAttachments == numFbColorAttachments);

        Framebuffer = fb;

        // transition all the color attachments
        for (uint32_t i = 0; i != numFbColorAttachments; i++)
        {
            var handle = fb.Colors[i].Texture;
            if (handle)
            {
                var colorTex = _ctx.TexturesPool.Get(handle);
                HxDebug.Assert(
                    colorTex != null && colorTex.Valid,
                    "Colors texture is null. Make sure the texture is created before binding it to the framebuffer."
                );
                if (colorTex is null)
                {
                    continue;
                }
                RecordImageLayoutBeforeTransition(colorTex);
                CmdBuffer.TransitionToColorAttachment(colorTex);
            }
            // handle MSAA
            handle = fb.Colors[i].ResolveTexture;
            if (handle)
            {
                var colorResolveTex = _ctx.TexturesPool.Get(handle);
                HxDebug.Assert(
                    colorResolveTex != null,
                    "Colors resolve texture is null. Make sure the texture is created before binding it to the framebuffer."
                );
                if (colorResolveTex is null)
                {
                    _logger.LogError(
                        $"Colors resolve texture {handle} is null. Make sure the texture is created before binding it to the framebuffer."
                    );
                    continue;
                }
                colorResolveTex.IsResolveAttachment = true;
                RecordImageLayoutBeforeTransition(colorResolveTex);
                CmdBuffer.TransitionToColorAttachment(colorResolveTex);
            }
        }

        var depthTex = fb.DepthStencil.Texture;
        {
            // transition depth-stencil attachment
            if (depthTex)
            {
                var depthImg = _ctx.TexturesPool.Get(depthTex);
                HxDebug.Assert(
                    depthImg != null,
                    "Depth attachment texture is null. Make sure the texture is created before binding it to the framebuffer."
                );
                HxDebug.Assert(
                    depthImg!.ImageFormat != VkFormat.Undefined,
                    "Invalid depth attachment format"
                );
                HxDebug.Assert(depthImg!.IsDepthFormat, "Invalid depth attachment format");
                var flags = depthImg.GetImageAspectFlags();
                RecordImageLayoutBeforeTransition(depthImg);
                depthImg.TransitionLayout(
                    CmdBuffer,
                    VK.VK_IMAGE_LAYOUT_DEPTH_STENCIL_ATTACHMENT_OPTIMAL,
                    new VkImageSubresourceRange(
                        flags,
                        0,
                        VK.VK_REMAINING_MIP_LEVELS,
                        0,
                        VK.VK_REMAINING_ARRAY_LAYERS
                    )
                );
            }
            // handle depth MSAA
            var handle = fb.DepthStencil.ResolveTexture;
            if (handle)
            {
                var depthResolveImg = _ctx.TexturesPool.Get(handle);
                HxDebug.Assert(
                    depthResolveImg != null,
                    "Depth resolve texture is null. Make sure the texture is created before binding it to the framebuffer."
                );
                HxDebug.Assert(
                    depthResolveImg!.IsDepthFormat,
                    "Invalid resolve depth attachment format"
                );
                depthResolveImg.IsResolveAttachment = true;
                var flags = depthResolveImg.GetImageAspectFlags();
                RecordImageLayoutBeforeTransition(depthResolveImg);
                depthResolveImg.TransitionLayout(
                    CmdBuffer,
                    VK.VK_IMAGE_LAYOUT_DEPTH_STENCIL_ATTACHMENT_OPTIMAL,
                    new VkImageSubresourceRange(
                        flags,
                        0,
                        VK.VK_REMAINING_MIP_LEVELS,
                        0,
                        VK.VK_REMAINING_ARRAY_LAYERS
                    )
                );
            }
        }

        // calculate and transition input attachments
        {
            var i = 0;
            for (; i < deps.InputAttachmentSpan.Length && deps.InputAttachmentSpan[i].Valid; ++i)
            {
                var handle = deps.InputAttachmentSpan[i];
                var tex = _ctx.TexturesPool.Get(handle);
                HxDebug.Assert(tex != null && tex.Valid);
                TransitionToRenderingLocalRead(handle);
                _inputAttachments.ImageInfos[i] = new()
                {
                    sampler = VkSampler.Null,
                    imageView = tex!.ImageView,
                    imageLayout = VkImageLayout.RenderingLocalRead,
                };
            }
            _inputAttachments.Count = (uint)i;
        }

        VkSampleCountFlags colorSamples = VkSampleCountFlags.Count1;
        uint32_t mipLevel = 0;
        uint32_t fbWidth = 0;
        uint32_t fbHeight = 0;

        var colorAttachments =
            stackalloc VkRenderingAttachmentInfo[Constants.MAX_COLOR_ATTACHMENTS];

        for (uint32_t i = 0; i < numFbColorAttachments; i++)
        {
            ref var attachment = ref fb.Colors[i];
            HxDebug.Assert(!attachment.Texture.Empty);

            var colorTexture = _ctx.TexturesPool.Get(attachment.Texture);
            HxDebug.Assert(
                colorTexture != null,
                "Colors texture is null. Make sure the texture is created before binding it to the framebuffer."
            );
            if (colorTexture is null)
            {
                _logger.LogError(
                    "Colors texture {HANDLE} is null. Make sure the texture is created before binding it to the framebuffer.",
                    attachment.Texture
                );
                continue; // skip if texture is not found
            }
            ref var descColor = ref renderPass.Colors[i];
            if (mipLevel > 0 && descColor.Level > 0)
            {
                HxDebug.Assert(
                    descColor.Level == mipLevel,
                    "All color attachments should have the same mip-level"
                );
            }
            var dim = colorTexture.Extent;
            if (fbWidth > 0)
            {
                HxDebug.Assert(dim.width == fbWidth, "All attachments should have the same width");
            }
            if (fbHeight > 0)
            {
                HxDebug.Assert(
                    dim.height == fbHeight,
                    "All attachments should have the same height"
                );
            }
            mipLevel = descColor.Level;
            fbWidth = dim.width;
            fbHeight = dim.height;
            colorSamples = colorTexture.SampleCount;
            colorAttachments[i] = new()
            {
                pNext = null,
                imageView = colorTexture.GetOrCreateVkImageViewForFramebuffer(
                    _ctx,
                    descColor.Level,
                    descColor.Layer,
                    ViewMask
                ),
                imageLayout = colorTexture.ImageLayout,
                resolveMode =
                    colorSamples > VkSampleCountFlags.Count1
                        ? descColor.ResolveMode.ResolveModeToVkResolveModeFlagBits(
                            VkResolveModeFlags.Max
                        )
                        : VkResolveModeFlags.None,
                resolveImageView = VkImageView.Null,
                resolveImageLayout = VkImageLayout.Undefined,
                loadOp = descColor.LoadOp.ToVk(),
                storeOp = descColor.StoreOp.ToVk(),
                clearValue = new() { color = descColor.ClearColor.ToVk() },
            };

            // handle MSAA
            if (attachment.ResolveTexture)
            {
                HxDebug.Assert(colorSamples > VkSampleCountFlags.Count1);
                HxDebug.Assert(
                    colorAttachments[i].storeOp == VkAttachmentStoreOp.DontCare,
                    "Multisampled attachments should have store op DONT_CARE."
                );
                HxDebug.Assert(
                    !attachment.ResolveTexture.Empty,
                    "Framebuffer attachment should contain a resolve texture"
                );
                var colorResolveTexture = _ctx.TexturesPool.Get(attachment.ResolveTexture);
                HxDebug.Assert(
                    colorResolveTexture != null,
                    "Colors resolve texture is null. Make sure the texture is created before binding it to the framebuffer."
                );
                if (colorResolveTexture is null)
                {
                    _logger.LogError(
                        "Colors resolve texture {TEXTURE} is null. Make sure the texture is created before binding it to the framebuffer.",
                        attachment.ResolveTexture
                    );
                    continue; // skip if texture is not found
                }
                colorAttachments[i].resolveImageView =
                    colorResolveTexture.GetOrCreateVkImageViewForFramebuffer(
                        _ctx,
                        descColor.Level,
                        descColor.Layer,
                        ViewMask
                    );
                colorAttachments[i].resolveImageLayout =
                    VK.VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL;
            }
        }

        VkRenderingAttachmentInfo depthAttachment = new();
        VkRenderingAttachmentInfo stencilAttachment = new();
        bool hasStencilAttachment = false;

        if (fb.DepthStencil.Texture)
        {
            var depthTexture = _ctx.TexturesPool.Get(fb.DepthStencil.Texture);
            HxDebug.Assert(
                depthTexture != null,
                "Depth attachment texture is null. Make sure the texture is created before binding it to the framebuffer."
            );
            if (depthTexture is null)
            {
                _logger.LogError(
                    "Depth attachment texture {TEXTURE} is null. Make sure the texture is created before binding it to the framebuffer.",
                    fb.DepthStencil.Texture
                );
                return; // skip if texture is not found
            }
            ref readonly var descDepth = ref renderPass.Depth;
            HxDebug.Assert(
                descDepth.Level == mipLevel,
                "Depth attachment should have the same mip-level as color attachments"
            );
            depthAttachment = new()
            {
                imageView = depthTexture.GetOrCreateVkImageViewForFramebuffer(
                    _ctx,
                    descDepth.Level,
                    descDepth.Layer,
                    ViewMask
                ),
                imageLayout = VK.VK_IMAGE_LAYOUT_DEPTH_STENCIL_ATTACHMENT_OPTIMAL,
                resolveMode = VK.VK_RESOLVE_MODE_NONE,
                resolveImageView = VkImageView.Null,
                resolveImageLayout = VK.VK_IMAGE_LAYOUT_UNDEFINED,
                loadOp = descDepth.LoadOp.ToVk(),
                storeOp = descDepth.StoreOp.ToVk(),
                clearValue = new()
                {
                    depthStencil = new(descDepth.ClearDepth, 0),
                },
            };
            // handle depth MSAA
            if (Framebuffer.DepthStencil.ResolveTexture)
            {
                HxDebug.Assert(depthTexture.SampleCount > VkSampleCountFlags.Count1);
                HxDebug.Assert(
                    numFbColorAttachments != 0 || colorSamples == depthTexture.SampleCount
                );
                ref readonly var attachment = ref fb.DepthStencil;
                HxDebug.Assert(
                    !attachment.ResolveTexture.Empty,
                    "Framebuffer depth attachment should contain a resolve texture"
                );
                HxDebug.Assert(
                    depthAttachment.storeOp == VkAttachmentStoreOp.DontCare,
                    "Multisampled attachments should have store op DONT_CARE."
                );
                var depthResolveTexture = _ctx.TexturesPool.Get(attachment.ResolveTexture);
                HxDebug.Assert(
                    depthResolveTexture != null,
                    "Depth resolve texture is null. Make sure the texture is created before binding it to the framebuffer."
                );
                if (depthResolveTexture is null)
                {
                    _logger.LogError(
                        "Depth resolve texture {TEXTURE} is null. Make sure the texture is created before binding it to the framebuffer.",
                        attachment.ResolveTexture
                    );
                    return; // skip if texture is not found
                }
                depthAttachment.resolveImageView =
                    depthResolveTexture.GetOrCreateVkImageViewForFramebuffer(
                        _ctx,
                        descDepth.Level,
                        descDepth.Layer,
                        ViewMask
                    );
                depthAttachment.resolveImageLayout =
                    VK.VK_IMAGE_LAYOUT_DEPTH_STENCIL_ATTACHMENT_OPTIMAL;
                depthAttachment.resolveMode =
                    descDepth.ResolveMode.ResolveModeToVkResolveModeFlagBits(
                        _ctx.VkPhysicalDeviceVulkan12Properties.supportedDepthResolveModes
                    );
            }
            ref readonly var descStencil = ref renderPass.Stencil;
            if (descStencil.LoadOp != LoadOp.Invalid)
            {
                HxDebug.Assert(
                    depthTexture.IsStencilFormat,
                    "The render pass uses stencil but the depth attachment has no stencil aspect."
                );
                hasStencilAttachment = depthTexture.IsStencilFormat;
                // Vulkan requires the same view as for depth. The rest is independent.
                stencilAttachment = depthAttachment;
                stencilAttachment.loadOp = descStencil.LoadOp.ToVk();
                stencilAttachment.storeOp = descStencil.StoreOp.ToVk();
                stencilAttachment.clearValue = new()
                {
                    depthStencil = new(0, descStencil.ClearStencil),
                };
                if (Framebuffer.DepthStencil.ResolveTexture)
                {
                    stencilAttachment.resolveMode =
                        descStencil.ResolveMode.ResolveModeToVkResolveModeFlagBits(
                            _ctx.VkPhysicalDeviceVulkan12Properties.supportedStencilResolveModes
                        );
                }
            }
            var dim = depthTexture.Extent;

            HxDebug.Assert(
                fbWidth == 0 || dim.width == fbWidth,
                "All attachments should have the same width"
            );
            HxDebug.Assert(
                fbHeight == 0 || dim.height == fbHeight,
                "All attachments should have the same height"
            );

            mipLevel = descDepth.Level;
            fbWidth = dim.width;
            fbHeight = dim.height;
        }

        uint32_t width = Math.Max(fbWidth >> (int)mipLevel, 1u);
        uint32_t height = Math.Max(fbHeight >> (int)mipLevel, 1u);
        var viewport = new ViewportF(0.0f, 0.0f, (float)width, (float)height, 0.0f, +1.0f);
        var scissor = new ScissorRect(0, 0, width, height);

        unsafe
        {
            VkRenderingInfo renderingInfo = new()
            {
                renderArea = new VkRect2D(
                    new VkOffset2D((int32_t)scissor.X, (int32_t)scissor.Y),
                    new VkExtent2D((int32_t)scissor.Width, (int32_t)scissor.Height)
                ),
                layerCount = renderPass.LayerCount,
                viewMask = renderPass.ViewMask,
                colorAttachmentCount = numFbColorAttachments,
                pColorAttachments = colorAttachments,
                pDepthAttachment = depthTex ? &depthAttachment : null,
                pStencilAttachment = hasStencilAttachment ? &stencilAttachment : null,
            };

            BindViewport(viewport);
            BindScissorRect(scissor);
            if (renderPass.DepthState is not null)
            {
                BindDepthState(renderPass.DepthState);
            }
            else
            {
                BindDepthState(
                    fb.DepthStencil.Texture ? DepthState.DefaultReversedZ : DepthState.Disabled
                );
            }

            _ctx.CheckAndUpdateDescriptorSets();

            _ctx.DeviceApi.vkCmdBeginRendering(CmdBuffer, &renderingInfo);
        }
    }

    /// <inheritdoc/>
    public void BindComputePipeline(in ComputePipelineHandle handle)
    {
        if (handle.Empty)
        {
            _logger.LogError("Cannot bind empty compute pipeline handle.");
            return;
        }

        CurrentPipelineGraphics = RenderPipelineHandle.Null;
        CurrentPipelineCompute = handle;

        var pipeline = _ctx.GetVkPipeline(handle);

        var cps = _ctx.ComputePipelinesPool.Get(handle);

        HxDebug.Assert(cps);
        HxDebug.Assert(pipeline != VkPipeline.Null);

        if (LastPipelineBound != pipeline)
        {
            LastPipelineBound = pipeline;
            _ctx.DeviceApi.vkCmdBindPipeline(CmdBuffer, VK.VK_PIPELINE_BIND_POINT_COMPUTE, pipeline);
            _ctx.BindDefaultDescriptorSets(
                CmdBuffer,
                VK.VK_PIPELINE_BIND_POINT_COMPUTE,
                cps!.PipelineLayout
            );
        }
    }

    /// <inheritdoc/>
    public void BindDepthState(DepthState desc)
    {
        var op = desc.CompareOp.ToVk();
        _ctx.DeviceApi.vkCmdSetDepthWriteEnable(
            CmdBuffer,
            desc.IsDepthWriteEnabled ? VK_BOOL.True : VK_BOOL.False
        );
        _ctx.DeviceApi.vkCmdSetDepthTestEnable(
            CmdBuffer,
            (op != VK.VK_COMPARE_OP_ALWAYS || desc.IsDepthWriteEnabled)
                ? VK_BOOL.True
                : VK_BOOL.False
        );

#if ANDROID
        // This is a workaround for the issue.
        // On Android (Mali-G715-Immortalis MC11 v1.r38p1-01eac0.c1a71ccca2acf211eb87c5db5322f569)
        // if depth-stencil texture is not set, call of vkCmdSetDepthCompareOp leads to disappearing of all content.
        if (!framebuffer_.depthStencil.texture)
        {
            return;
        }
#endif
        _ctx.DeviceApi.vkCmdSetDepthCompareOp(CmdBuffer, op);
        _ctx.DeviceApi.vkCmdSetDepthBiasEnable(
            CmdBuffer,
            desc.IsDepthBiasEnabled ? VK_BOOL.True : VK_BOOL.False
        );
        if (desc.IsDepthBiasEnabled)
        {
            _ctx.DeviceApi.vkCmdSetDepthBias(
                CmdBuffer,
                desc.DepthBiasConstantFactor,
                desc.DepthBiasClamp,
                desc.DepthBiasSlopeFactor
            );
        }
    }

    /// <inheritdoc/>
    public void BindIndexBuffer(
        in BufferHandle indexBuffer,
        IndexFormat indexFormat,
        size_t indexBufferOffset
    )
    {
        if (!indexBuffer)
        {
            _logger.LogError("Bind index buffer failed. Handle is not valid.");
            return;
        }
        var buf = _ctx.BuffersPool.Get(indexBuffer);

        HxDebug.Assert(
            buf is not null && buf.VkUsageFlags.HasAllFlags(VK.VK_BUFFER_USAGE_INDEX_BUFFER_BIT)
        );

        var type = indexFormat.ToVk();
        _ctx.DeviceApi.vkCmdBindIndexBuffer(CmdBuffer, buf!.VkBuffer, indexBufferOffset, type);
    }

    /// <inheritdoc/>
    public void BindRenderPipeline(in RenderPipelineHandle handle, ReadOnlySpan<bool> colorWrites)
    {
        if (!handle)
        {
            _logger.LogError("Bind render pipeline failed. Handle is not valid.");
            return;
        }

        CurrentPipelineGraphics = handle;
        CurrentPipelineCompute = ComputePipelineHandle.Null;

        var rps = _ctx.RenderPipelinesPool.Get(handle);

        HxDebug.Assert(rps != null, "Render pipeline state is not valid.");

        bool hasDepthAttachmentPipeline = rps!.Desc.DepthFormat != Format.Invalid;
        bool hasDepthAttachmentPass = Framebuffer.DepthStencil.Texture.Valid;
        uint numOutputAttachments = Framebuffer.GetNumColorAttachments();

        if (hasDepthAttachmentPipeline != hasDepthAttachmentPass)
        {
            HxDebug.Assert(
                false,
                "Make sure your render pass and render pipeline both have matching depth attachments"
            );
        }

        var pipeline = _ctx.GetVkPipeline(handle, ViewMask);

        HxDebug.Assert(pipeline.IsNotNull, "Pipeline is not valid.");

        if (LastPipelineBound != pipeline)
        {
            LastPipelineBound = pipeline;
            _ctx.DeviceApi.vkCmdBindPipeline(CmdBuffer, VK.VK_PIPELINE_BIND_POINT_GRAPHICS, pipeline);
            _ctx.BindDefaultDescriptorSets(
                CmdBuffer,
                VK.VK_PIPELINE_BIND_POINT_GRAPHICS,
                rps.PipelineLayout
            );
            _ctx.DeviceApi.vkCmdSetCullMode(CmdBuffer, rps.Desc.CullMode.ToVk());
            unsafe
            {
                if (_inputAttachments.Count > 0)
                {
                    var writes = stackalloc VkWriteDescriptorSet[Constants.MAX_COLOR_ATTACHMENTS];
                    using var pImageInfos = _inputAttachments.ImageInfos.Pin();
                    for (uint i = 0; i < _inputAttachments.Count; ++i)
                    {
                        writes[i] = new()
                        {
                            dstSet = VkDescriptorSet.Null, // ignored for push descriptors
                            dstBinding = i,
                            dstArrayElement = 0,
                            descriptorCount = 1,
                            descriptorType = VkDescriptorType.InputAttachment,
                            pImageInfo = &((VkDescriptorImageInfo*)pImageInfos.Pointer)[i],
                        };
                    }
                    _ctx.DeviceApi.vkCmdPushDescriptorSetKHR(
                        CmdBuffer,
                        VK.VK_PIPELINE_BIND_POINT_GRAPHICS,
                        rps.PipelineLayout,
                        VulkanContext.KDescriptorSetInputAttachments,
                        _inputAttachments.Count,
                        writes
                    );
                }
                if (colorWrites.Length > 0)
                {
                    var attachmentWrites = stackalloc VK_BOOL[Constants.MAX_COLOR_ATTACHMENTS];
                    attachmentWrites[0] = false; // avoid validation error when numOutputAttachments is 0
                    for (var i = 0; i < numOutputAttachments && i < colorWrites.Length; i++)
                    {
                        attachmentWrites[i] = colorWrites[i] ? VK_BOOL.True : VK_BOOL.False;
                    }
                    _ctx.DeviceApi.vkCmdSetColorWriteEnableEXT(
                        CmdBuffer,
                        Math.Max(numOutputAttachments, 1), // avoid validation error when numOutputAttachments is 0
                        attachmentWrites
                    );
                }
            }
        }
    }

    public void BindRenderPipeline(in RenderPipelineHandle handle)
    {
        BindRenderPipeline(handle, _colorWritesAll);
    }

    /// <inheritdoc/>
    public void BindScissorRect(ScissorRect rect)
    {
        VkRect2D scissor = new(
            new VkOffset2D((int32_t)rect.X, (int32_t)rect.Y),
            new VkExtent2D(rect.Width, rect.Height)
        );
        unsafe
        {
            _ctx.DeviceApi.vkCmdSetScissor(CmdBuffer, 0, 1, &scissor);
        }
    }

    /// <inheritdoc/>
    public void BindVertexBuffer(uint index, in BufferHandle buffer, size_t bufferOffset)
    {
        if (buffer.Empty)
        {
            return;
        }

        var buf = _ctx.BuffersPool.Get(buffer);
        HxDebug.Assert(
            buf,
            "Vertex buffer is null. Make sure the buffer is created before binding it."
        );
        if (buf is null || !buf.Valid)
        {
            _logger.LogError("Bind vertex buffer failed. Buffer handle is not valid.");
            return;
        }
        HxDebug.Assert(buf.VkUsageFlags.HasAllFlags(VK.VK_BUFFER_USAGE_VERTEX_BUFFER_BIT));
        unsafe
        {
            var vkBuffer = buf.VkBuffer;
            ulong offset = bufferOffset; // Vulkan uses ulong for offsets
            _ctx.DeviceApi.vkCmdBindVertexBuffers2(CmdBuffer, index, 1, &vkBuffer, &offset, null, null);
        }
    }

    /// <inheritdoc/>
    public void BindViewport(ViewportF viewport)
    {
        // https://www.saschawillems.de/blog/2019/03/29/flipping-the-vulkan-viewport/
        VkViewport vp = new()
        {
            x = viewport.X, // float x;
            y = viewport.Height - viewport.Y, // float y;
            width = viewport.Width, // float width;
            height = -viewport.Height, // float height;
            minDepth = viewport.MinDepth, // float minDepth;
            maxDepth = viewport.MaxDepth, // float maxDepth;
        };
        unsafe
        {
            _ctx.DeviceApi.vkCmdSetViewport(CmdBuffer, 0, 1, &vp);
        }
    }

    /// <inheritdoc/>
    public void SetCullMode(CullMode mode)
    {
        _ctx.DeviceApi.vkCmdSetCullMode(CmdBuffer, mode.ToVk());
    }

    /// <inheritdoc/>
    public void ClearColorImage(in TextureHandle tex, Color4 value, TextureLayers layers)
    {
        unsafe
        {
            HxDebug.Assert(cond: Unsafe.SizeOf<Color4>() == Unsafe.SizeOf<VkClearColorValue>());
        }

        var img = _ctx.TexturesPool.Get(tex);

        if (img is null || !img.Valid)
        {
            return;
        }

        VkImageSubresourceRange range = new()
        {
            aspectMask = img.GetImageAspectFlags(),
            baseMipLevel = layers.MipLevel,
            levelCount = VK.VK_REMAINING_MIP_LEVELS,
            baseArrayLayer = layers.Layer,
            layerCount = layers.NumLayers,
        };

        _ctx.ImageMemoryBarrier2(
            CmdBuffer,
            img.Image,
            new StageAccess2
            {
                Stage = VkPipelineStageFlags2.AllCommands,
                Access = VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite,
            },
            new StageAccess2
            {
                Stage = VkPipelineStageFlags2.Transfer,
                Access = VkAccessFlags2.TransferWrite,
            },
            img.ImageLayout,
            VK.VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
            range
        );

        var vkClearValue = value.ToVk();
        unsafe
        {
            _ctx.DeviceApi.vkCmdClearColorImage(
                CmdBuffer,
                img.Image,
                VK.VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
                &vkClearValue,
                1,
                &range
            );
        }
        // a ternary cascade...
        VkImageLayout newLayout =
            img.ImageLayout == VK.VK_IMAGE_LAYOUT_UNDEFINED
                ? (
                    img.IsAttachment ? VK.VK_IMAGE_LAYOUT_ATTACHMENT_OPTIMAL
                    : img.IsSampledImage ? VK.VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL
                    : VK.VK_IMAGE_LAYOUT_GENERAL
                )
                : img.ImageLayout;

        _ctx.ImageMemoryBarrier2(
            CmdBuffer,
            img.Image,
            new StageAccess2()
            {
                Stage = VkPipelineStageFlags2.Transfer,
                Access = VkAccessFlags2.TransferWrite,
            },
            new StageAccess2
            {
                Stage = VkPipelineStageFlags2.AllCommands,
                Access = VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite,
            },
            VK.VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
            newLayout,
            range
        );

        RecordImageLayoutBeforeTransition(img);
        img.ImageLayout = newLayout;
    }

    /// <inheritdoc/>
    public void ClearDepthStencilImage(in TextureHandle tex, float depth = 0, uint stencil = 0)
    {
        var img = _ctx.TexturesPool.Get(tex);

        if (img is null || !img.Valid)
        {
            return;
        }
        VkImageSubresourceRange range = new()
        {
            aspectMask = img.GetImageAspectFlags(),
            baseMipLevel = 0,
            levelCount = VK.VK_REMAINING_MIP_LEVELS,
            baseArrayLayer = 0,
            layerCount = 1,
        };

        _ctx.ImageMemoryBarrier2(
            CmdBuffer,
            img.Image,
            new StageAccess2
            {
                Stage = VkPipelineStageFlags2.AllCommands,
                Access = VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite,
            },
            new StageAccess2
            {
                Stage = VkPipelineStageFlags2.Transfer,
                Access = VkAccessFlags2.TransferWrite,
            },
            img.ImageLayout,
            VK.VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
            range
        );

        unsafe
        {
            VkClearDepthStencilValue vkClearValue = new(depth, stencil);
            _ctx.DeviceApi.vkCmdClearDepthStencilImage(
                CmdBuffer,
                img.Image,
                VK.VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
                &vkClearValue,
                1,
                &range
            );
        }
        // a ternary cascade...
        VkImageLayout newLayout =
            img.ImageLayout == VK.VK_IMAGE_LAYOUT_UNDEFINED
                ? (
                    img.IsAttachment ? VK.VK_IMAGE_LAYOUT_ATTACHMENT_OPTIMAL
                    : img.IsSampledImage ? VK.VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL
                    : VK.VK_IMAGE_LAYOUT_GENERAL
                )
                : img.ImageLayout;

        _ctx.ImageMemoryBarrier2(
            CmdBuffer,
            img.Image,
            new StageAccess2()
            {
                Stage = VkPipelineStageFlags2.Transfer,
                Access = VkAccessFlags2.TransferWrite,
            },
            new StageAccess2
            {
                Stage = VkPipelineStageFlags2.AllCommands,
                Access = VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite,
            },
            VK.VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
            newLayout,
            range
        );

        RecordImageLayoutBeforeTransition(img);
        img.ImageLayout = newLayout;
    }

    /// <inheritdoc/>
    public void CopyImage(
        in TextureHandle src,
        in TextureHandle dst,
        Dimensions extent,
        Offset3D srcOffset,
        Offset3D dstOffset,
        TextureLayers srcLayers,
        TextureLayers dstLayers
    )
    {
        var imgSrc = _ctx.TexturesPool.Get(src);
        var imgDst = _ctx.TexturesPool.Get(dst);

        HxDebug.Assert(imgSrc is not null && imgDst is not null);
        HxDebug.Assert(srcLayers.NumLayers == dstLayers.NumLayers);

        if (!imgSrc!.Valid || !imgDst!.Valid)
        {
            _logger.LogError("Cannot copy image. Source or destination image is not valid.");
            return;
        }

        VkImageSubresourceRange rangeSrc = new()
        {
            aspectMask = imgSrc.GetImageAspectFlags(),
            baseMipLevel = srcLayers.MipLevel,
            levelCount = 1,
            baseArrayLayer = srcLayers.Layer,
            layerCount = srcLayers.NumLayers,
        };
        VkImageSubresourceRange rangeDst = new()
        {
            aspectMask = imgDst.GetImageAspectFlags(),
            baseMipLevel = dstLayers.MipLevel,
            levelCount = 1,
            baseArrayLayer = dstLayers.Layer,
            layerCount = dstLayers.NumLayers,
        };

        HxDebug.Assert(imgSrc.ImageLayout != VK.VK_IMAGE_LAYOUT_UNDEFINED);

        VkExtent3D dstExtent = imgDst.Extent;
        bool coversFullDstImage =
            dstExtent.width == extent.Width
            && dstExtent.height == extent.Height
            && dstExtent.depth == extent.Depth
            && dstOffset.X == 0
            && dstOffset.Y == 0
            && dstOffset.Z == 0;

        HxDebug.Assert(coversFullDstImage || imgDst.ImageLayout != VK.VK_IMAGE_LAYOUT_UNDEFINED);

        _ctx.ImageMemoryBarrier2(
            CmdBuffer,
            imgSrc.Image,
            new StageAccess2
            {
                Stage = VkPipelineStageFlags2.AllCommands,
                Access = VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite,
            },
            new StageAccess2
            {
                Stage = VkPipelineStageFlags2.Transfer,
                Access = VkAccessFlags2.TransferRead,
            },
            imgSrc.ImageLayout,
            VK.VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,
            rangeSrc
        );
        _ctx.ImageMemoryBarrier2(
            CmdBuffer,
            imgDst.Image,
            new StageAccess2
            {
                Stage = VkPipelineStageFlags2.AllCommands,
                Access = VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite,
            },
            new StageAccess2
            {
                Stage = VkPipelineStageFlags2.Transfer,
                Access = VkAccessFlags2.TransferWrite,
            },
            coversFullDstImage ? VK.VK_IMAGE_LAYOUT_UNDEFINED : imgDst.ImageLayout,
            VK.VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
            rangeDst
        );

        VkImageCopy regionCopy = new()
        {
            srcSubresource = new()
            {
                aspectMask = imgSrc.GetImageAspectFlags(),
                mipLevel = srcLayers.MipLevel,
                baseArrayLayer = srcLayers.Layer,
                layerCount = srcLayers.NumLayers,
            },
            srcOffset = new()
            {
                x = srcOffset.X,
                y = srcOffset.Y,
                z = srcOffset.Z,
            },
            dstSubresource = new()
            {
                aspectMask = imgDst.GetImageAspectFlags(),
                mipLevel = dstLayers.MipLevel,
                baseArrayLayer = dstLayers.Layer,
                layerCount = dstLayers.NumLayers,
            },
            dstOffset = new()
            {
                x = dstOffset.X,
                y = dstOffset.Y,
                z = dstOffset.Z,
            },
            extent = new()
            {
                width = extent.Width,
                height = extent.Height,
                depth = extent.Depth,
            },
        };
        VkImageBlit regionBlit = new()
        {
            srcSubresource = regionCopy.srcSubresource,
            dstSubresource = regionCopy.dstSubresource,
        };
        regionBlit.srcOffsets[0] = new VkOffset3D(srcOffset.X, srcOffset.Y, srcOffset.Z);
        regionBlit.srcOffsets[1] = new VkOffset3D(
            (int)(srcOffset.X + extent.Width),
            (int)(srcOffset.Y + extent.Height),
            (int)(srcOffset.Z + extent.Depth)
        );
        regionBlit.dstOffsets[0] = new VkOffset3D(dstOffset.X, dstOffset.Y, dstOffset.Z);
        regionBlit.dstOffsets[1] = new VkOffset3D(
            (int)(dstOffset.X + extent.Width),
            (int)(dstOffset.Y + extent.Height),
            (int)(dstOffset.Z + extent.Depth)
        );
        bool isCompatible =
            imgSrc.ImageFormat.GetBytesPerPixel() == imgDst.ImageFormat.GetBytesPerPixel();

        if (isCompatible)
        {
            unsafe
            {
                _ctx.DeviceApi.vkCmdCopyImage(
                    CmdBuffer,
                    imgSrc.Image,
                    VK.VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,
                    imgDst.Image,
                    VK.VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
                    1,
                    &regionCopy
                );
            }
        }
        else
        {
            unsafe
            {
                _ctx.DeviceApi.vkCmdBlitImage(
                    CmdBuffer,
                    imgSrc.Image,
                    VK.VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,
                    imgDst.Image,
                    VK.VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
                    1,
                    &regionBlit,
                    VK.VK_FILTER_LINEAR
                );
            }
        }
        _ctx.ImageMemoryBarrier2(
            CmdBuffer,
            imgSrc.Image,
            new StageAccess2()
            {
                Stage = VkPipelineStageFlags2.Transfer,
                Access = VkAccessFlags2.TransferRead,
            },
            new StageAccess2()
            {
                Stage = VkPipelineStageFlags2.AllCommands,
                Access = VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite,
            },
            VK.VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,
            imgSrc.ImageLayout,
            rangeSrc
        );

        // a ternary cascade...
        VkImageLayout newLayout =
            imgDst.ImageLayout == VK.VK_IMAGE_LAYOUT_UNDEFINED
                ? (
                    imgDst.IsAttachment ? VK.VK_IMAGE_LAYOUT_ATTACHMENT_OPTIMAL
                    : imgDst.IsSampledImage ? VK.VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL
                    : VK.VK_IMAGE_LAYOUT_GENERAL
                )
                : imgDst.ImageLayout;

        _ctx.ImageMemoryBarrier2(
            CmdBuffer,
            imgDst.Image,
            new StageAccess2()
            {
                Stage = VkPipelineStageFlags2.Transfer,
                Access = VkAccessFlags2.TransferWrite,
            },
            new StageAccess2()
            {
                Stage = VkPipelineStageFlags2.AllCommands,
                Access = VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite,
            },
            VK.VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
            newLayout,
            rangeDst
        );

        RecordImageLayoutBeforeTransition(imgDst);
        imgDst.ImageLayout = newLayout;
    }

    /// <inheritdoc/>
    public void DispatchThreadGroups(Dimensions threadgroupCount, Dependencies deps)
    {
        HxDebug.Assert(!IsRendering);

        foreach (var handle in deps.TextureSpan)
        {
            UseComputeTexture(handle, VkPipelineStageFlags2.ComputeShader);
        }
        Barrier(deps.BufferSpan, false);

        _ctx.DeviceApi.vkCmdDispatch(
            CmdBuffer,
            threadgroupCount.Width,
            threadgroupCount.Height,
            threadgroupCount.Depth
        );

        // Conservatively treat every buffer the dispatch depends on as potentially written by the
        // compute shader: record a ComputeShader/ShaderWrite source and mark dirty, so the next read
        // of the buffer emits a correctly-sourced barrier. (The engine cannot otherwise observe shader
        // writes; buffers a dispatch writes must be listed in deps, which is the existing contract.)
        foreach (var handle in deps.BufferSpan)
        {
            var buf = _ctx.BuffersPool.Get(handle);
            if (buf is not null && buf.Valid)
            {
                buf.RecordWrite(PipelineStageFlags.ComputeShader, AccessFlags.ShaderWrite);
            }
        }
        ++DispatchCallCount;
    }

    /// <inheritdoc/>
    public void Draw(uint vertexCount, uint CmdBufferCount, uint firstVertex, uint baseCmdBuffer)
    {
        if (vertexCount == 0)
        {
            _logger.LogWarning("Unable to Draw. Vertex count is zero.");
            return;
        }

        _ctx.DeviceApi.vkCmdDraw(CmdBuffer, vertexCount, CmdBufferCount, firstVertex, baseCmdBuffer);
        ++DrawCallCount;
    }

    /// <inheritdoc/>
    public void DrawIndexed(
        uint indexCount,
        uint CmdBufferCount,
        uint firstIndex,
        int vertexOffset,
        uint baseCmdBuffer
    )
    {
        if (indexCount == 0)
        {
            _logger.LogWarning("Unable to DrawIndexed. IndexCount is zero.");
            return;
        }

        _ctx.DeviceApi.vkCmdDrawIndexed(
            CmdBuffer,
            indexCount,
            CmdBufferCount,
            firstIndex,
            vertexOffset,
            baseCmdBuffer
        );
        ++DrawCallCount;
    }

    /// <inheritdoc/>
    public void DrawIndexedIndirect(
        in BufferHandle indirectBuffer,
        uint indirectBufferOffset,
        uint drawCount,
        uint stride
    )
    {
        var bufIndirect = _ctx.BuffersPool.Get(indirectBuffer);

        HxDebug.Assert(bufIndirect);
        unsafe
        {
            _ctx.DeviceApi.vkCmdDrawIndexedIndirect(
                CmdBuffer,
                bufIndirect!.VkBuffer,
                indirectBufferOffset,
                drawCount,
                stride > 0 ? stride : (uint)sizeof(VkDrawIndexedIndirectCommand)
            );
        }
        DrawCallCount += drawCount;
    }

    /// <inheritdoc/>
    public void DrawIndexedIndirectCount(
        in BufferHandle indirectBuffer,
        uint indirectBufferOffset,
        in BufferHandle countBuffer,
        uint countBufferOffset,
        uint maxDrawCount,
        uint stride
    )
    {
        var bufIndirect = _ctx.BuffersPool.Get(indirectBuffer);
        var bufCount = _ctx.BuffersPool.Get(countBuffer);

        HxDebug.Assert(bufIndirect);
        HxDebug.Assert(bufCount);
        unsafe
        {
            _ctx.DeviceApi.vkCmdDrawIndexedIndirectCount(
                CmdBuffer,
                bufIndirect!.VkBuffer,
                indirectBufferOffset,
                bufCount!.VkBuffer,
                countBufferOffset,
                maxDrawCount,
                stride > 0 ? stride : (uint)sizeof(VkDrawIndexedIndirectCommand)
            );
        }
        DrawCallCount += maxDrawCount;
    }

    /// <inheritdoc/>
    public void DrawIndirect(
        in BufferHandle indirectBuffer,
        uint indirectBufferOffset,
        uint drawCount,
        uint stride
    )
    {
        var bufIndirect = _ctx.BuffersPool.Get(indirectBuffer);

        HxDebug.Assert(bufIndirect);
        unsafe
        {
            _ctx.DeviceApi.vkCmdDrawIndirect(
                CmdBuffer,
                bufIndirect!.VkBuffer,
                indirectBufferOffset,
                drawCount,
                stride > 0 ? stride : (uint)sizeof(VkDrawIndirectCommand)
            );
        }
        DrawCallCount += drawCount;
    }

    /// <inheritdoc/>
    public void DrawMeshTasks(Dimensions threadgroupCount)
    {
        _ctx.DeviceApi.vkCmdDrawMeshTasksEXT(
            CmdBuffer,
            threadgroupCount.Width,
            threadgroupCount.Height,
            threadgroupCount.Depth
        );
        ++DrawCallCount;
    }

    /// <inheritdoc/>
    public void DrawMeshTasksIndirect(
        in BufferHandle indirectBuffer,
        uint indirectBufferOffset,
        uint drawCount,
        uint stride
    )
    {
        var bufIndirect = _ctx.BuffersPool.Get(indirectBuffer);

        HxDebug.Assert(bufIndirect);
        unsafe
        {
            _ctx.DeviceApi.vkCmdDrawMeshTasksIndirectEXT(
                CmdBuffer,
                bufIndirect!.VkBuffer,
                indirectBufferOffset,
                drawCount,
                stride > 0 ? stride : (uint)sizeof(VkDrawMeshTasksIndirectCommandEXT)
            );
        }
        DrawCallCount += drawCount;
    }

    /// <inheritdoc/>
    public void DrawMeshTasksIndirectCount(
        in BufferHandle indirectBuffer,
        uint indirectBufferOffset,
        in BufferHandle countBuffer,
        uint countBufferOffset,
        uint maxDrawCount,
        uint stride
    )
    {
        var bufIndirect = _ctx.BuffersPool.Get(indirectBuffer);
        var bufCount = _ctx.BuffersPool.Get(countBuffer);

        HxDebug.Assert(bufIndirect);
        HxDebug.Assert(bufCount);
        unsafe
        {
            _ctx.DeviceApi.vkCmdDrawMeshTasksIndirectCountEXT(
                CmdBuffer,
                bufIndirect!.VkBuffer,
                indirectBufferOffset,
                bufCount!.VkBuffer,
                countBufferOffset,
                maxDrawCount,
                stride > 0 ? stride : (uint)sizeof(VkDrawMeshTasksIndirectCommandEXT)
            );
        }
        DrawCallCount += maxDrawCount;
    }

    /// <inheritdoc/>
    public void EndRendering()
    {
        IsRendering = false;

        _ctx.DeviceApi.vkCmdEndRendering(CmdBuffer);

        Framebuffer = Framebuffer.Null;
    }

    /// <inheritdoc/>
    public void ExecuteCommands(params ICommandBuffer[] secondaryBuffers)
    {
        if (IsSecondary)
        {
            _logger.LogError(
                "Cannot execute secondary command buffers from a secondary command buffer."
            );
            return;
        }

        if (!IsRendering)
        {
            _logger.LogError("ExecuteCommands must be called within an active render pass.");
            return;
        }

        if (secondaryBuffers == null || secondaryBuffers.Length == 0)
        {
            return;
        }

        unsafe
        {
            var vkBuffers = stackalloc VkCommandBuffer[secondaryBuffers.Length];
            int validCount = 0;

            for (int i = 0; i < secondaryBuffers.Length; i++)
            {
                if (secondaryBuffers[i] is CommandBuffer vkCmdBuffer)
                {
                    if (!vkCmdBuffer.IsSecondary)
                    {
                        _logger.LogWarning(
                            $"Command buffer at index {i} is not a secondary buffer. Skipping."
                        );
                        continue;
                    }

                    vkBuffers[validCount++] = vkCmdBuffer.CmdBuffer;
                    DrawCallCount += vkCmdBuffer.DrawCallCount;
                }
                else
                {
                    _logger.LogWarning(
                        $"Command buffer at index {i} is not a Vulkan command buffer. Skipping."
                    );
                }
            }

            if (validCount > 0)
            {
                _ctx.DeviceApi.vkCmdExecuteCommands(CmdBuffer, (uint)validCount, vkBuffers);
            }
        }
    }

    /// <inheritdoc/>
    public void NextSubpass()
    {
        HxDebug.Assert(IsRendering);
        if (!_ctx.SupportsSubpass)
        {
            throw new NotSupportedException(
                "Subpass rendering is not supported by the current context."
            );
        }
        unsafe
        {
            // Issue the self-dependency barrier: color-attachment-write → fragment-shader-read.
            VkMemoryBarrier2 memoryBarrier = new()
            {
                srcStageMask = VkPipelineStageFlags2.ColorAttachmentOutput,
                srcAccessMask = VkAccessFlags2.ColorAttachmentWrite,
                dstStageMask = VkPipelineStageFlags2.FragmentShader,
                dstAccessMask = VkAccessFlags2.InputAttachmentRead,
            };

            VkDependencyInfo dependencyInfo = new()
            {
                dependencyFlags = VK.VK_DEPENDENCY_BY_REGION_BIT,
                memoryBarrierCount = 1,
                pMemoryBarriers = &memoryBarrier,
            };

            _ctx.DeviceApi.vkCmdPipelineBarrier2(CmdBuffer, &dependencyInfo);
        }
    }

    /// <inheritdoc/>
    public void FillBuffer(in BufferHandle buffer, size_t bufferOffset, size_t size, size_t data)
    {
        HxDebug.Assert(buffer);
        HxDebug.Assert(size > 0);
        HxDebug.Assert(size % 4 == 0);
        HxDebug.Assert(bufferOffset % 4 == 0);

        var buf = _ctx.BuffersPool.Get(buffer);

        HxDebug.Assert(buf);

        if (buf is null || !buf.Valid)
        {
            _logger.LogError("FillBuffer failed. Buffer handle is not valid.");
            return;
        }

        _ctx.BufferBarrier2(
            CmdBuffer,
            buf,
            VkPipelineStageFlags2.AllCommands,
            VkPipelineStageFlags2.Transfer
        );

        _ctx.DeviceApi.vkCmdFillBuffer(CmdBuffer, buf!.VkBuffer, bufferOffset, size, data);

        var dstStage = VkPipelineStageFlags2.VertexShader;

        if (buf.VkUsageFlags.HasAllFlags(VK.VK_BUFFER_USAGE_INDIRECT_BUFFER_BIT))
        {
            dstStage |= VkPipelineStageFlags2.DrawIndirect;
        }
        if (buf.VkUsageFlags.HasAllFlags(VK.VK_BUFFER_USAGE_VERTEX_BUFFER_BIT))
        {
            dstStage |= VkPipelineStageFlags2.VertexInput;
        }

        _ctx.BufferBarrier2(CmdBuffer, buf, VkPipelineStageFlags2.Transfer, dstStage);
        buf.ClearDirty();
    }

    /// <inheritdoc/>
    public void CopyBuffer(
        in BufferHandle src,
        size_t srcOffset,
        in BufferHandle dst,
        size_t dstOffset,
        size_t size
    )
    {
        HxDebug.Assert(src.Valid);
        HxDebug.Assert(dst.Valid);
        HxDebug.Assert(size > 0);

        if (src == dst)
        {
            if (srcOffset < dstOffset)
            {
                HxDebug.Assert(dstOffset - srcOffset >= size);
            }
            else
            {
                HxDebug.Assert(srcOffset - dstOffset >= size);
            }
        }

        var srcBuf = _ctx.BuffersPool.Get(src);
        var dstBuf = _ctx.BuffersPool.Get(dst);
        HxDebug.Assert(srcBuf != null && srcBuf.Valid);
        HxDebug.Assert(dstBuf != null && dstBuf.Valid);
        _ctx.BufferBarrier2(
            CmdBuffer,
            srcBuf!,
            VkPipelineStageFlags2.AllCommands,
            VkPipelineStageFlags2.Transfer
        );
        _ctx.BufferBarrier2(
            CmdBuffer,
            dstBuf!,
            VkPipelineStageFlags2.AllCommands,
            VkPipelineStageFlags2.Transfer
        );
        unsafe
        {
            VkBufferCopy2 copyRegion = new()
            {
                sType = VkStructureType.BufferCopy2,
                srcOffset = srcOffset,
                dstOffset = dstOffset,
                size = size,
            };

            VkCopyBufferInfo2 copyInfo = new()
            {
                sType = VkStructureType.CopyBufferInfo2,
                srcBuffer = srcBuf!.VkBuffer,
                dstBuffer = dstBuf!.VkBuffer,
                regionCount = 1,
                pRegions = &copyRegion,
            };

            _ctx.DeviceApi.vkCmdCopyBuffer2(CmdBuffer, &copyInfo);

            var srcStage = VkPipelineStageFlags2.VertexShader;

            if (srcBuf.VkUsageFlags.HasAllFlags(VK.VK_BUFFER_USAGE_INDIRECT_BUFFER_BIT))
            {
                srcStage |= VkPipelineStageFlags2.DrawIndirect;
            }
            if (srcBuf.VkUsageFlags.HasAllFlags(VK.VK_BUFFER_USAGE_VERTEX_BUFFER_BIT))
            {
                srcStage |= VkPipelineStageFlags2.VertexInput;
            }

            var dstStage = VkPipelineStageFlags2.VertexShader | VkPipelineStageFlags2.ComputeShader;

            if (dstBuf.VkUsageFlags.HasAllFlags(VK.VK_BUFFER_USAGE_INDIRECT_BUFFER_BIT))
            {
                dstStage |= VkPipelineStageFlags2.DrawIndirect;
            }
            if (dstBuf.VkUsageFlags.HasAllFlags(VK.VK_BUFFER_USAGE_VERTEX_BUFFER_BIT))
            {
                dstStage |= VkPipelineStageFlags2.VertexInput;
            }

            _ctx.BufferBarrier2(CmdBuffer, srcBuf!, VkPipelineStageFlags2.Transfer, srcStage);
            _ctx.BufferBarrier2(CmdBuffer, dstBuf!, VkPipelineStageFlags2.Transfer, dstStage);
        }
        dstBuf?.ClearDirty();
    }

    /// <inheritdoc/>
    public void GenerateMipmap(in TextureHandle handle)
    {
        if (handle.Empty)
        {
            return;
        }

        var tex = _ctx.TexturesPool.Get(handle);
        HxDebug.Assert(tex is not null && tex.Valid, "Texture is null or not valid.");
        if (tex is null || !tex.Valid || tex.IsSwapchainImage)
        {
            _logger.LogError("Cannot generate mipmap for swapchain image or invalid texture.");
            return;
        }
        if (tex.NumLevels <= 1)
        {
            return;
        }

        HxDebug.Assert(tex.ImageLayout != VK.VK_IMAGE_LAYOUT_UNDEFINED);

        tex.GenerateMipmap(CmdBuffer);
    }

    /// <inheritdoc/>
    public void InsertDebugEventLabel(ReadOnlySpan<byte> label, Color4 color)
    {
        if (!_ctx.Config.EnableDebugLabels)
        {
            return;
        }
        HxDebug.Assert(!label.IsEmpty);

        if (label.IsEmpty)
        {
            return;
        }
        unsafe
        {
            fixed (byte* pLabel = label)
            {
                VkDebugUtilsLabelEXT utilsLabel = new() { pNext = null, pLabelName = pLabel };
                color.CopyTo(utilsLabel.color, 4);
                _ctx.InstanceApi.vkCmdInsertDebugUtilsLabelEXT(CmdBuffer, &utilsLabel);
            }
        }
    }

    /// <inheritdoc/>
    public void PushConstants(nint data, uint size, uint offset)
    {
        HxDebug.Assert(size % 4 == 0); // VUID-vkCmdPushConstants-size-00369: size must be a multiple of 4

        // check push constant size is within max size
        ref readonly var limits = ref _ctx.GetVkPhysicalDeviceProperties().limits;
        if (!(size + offset <= limits.maxPushConstantsSize))
        {
            _logger.LogWarning(
                "Push constants size exceeded {SIZE} (max {MAX} bytes)",
                size + offset,
                limits.maxPushConstantsSize
            );
        }

        if (CurrentPipelineGraphics.Empty && CurrentPipelineCompute.Empty)
        {
            _logger.LogError("No pipeline bound - cannot set push constants");
            return;
        }

        var stateGraphics = CurrentPipelineGraphics.Empty
            ? RenderPipelineState.Null
            : _ctx.RenderPipelinesPool.Get(CurrentPipelineGraphics);
        var stateCompute = CurrentPipelineCompute.Empty
            ? ComputePipelineState.Null
            : _ctx.ComputePipelinesPool.Get(CurrentPipelineCompute);

        HxDebug.Assert(stateGraphics || stateCompute);

        VkPipelineLayout layout = stateGraphics
            ? stateGraphics!.PipelineLayout
            : stateCompute!.PipelineLayout;
        VkShaderStageFlags shaderStageFlags = stateGraphics
            ? stateGraphics!.ShaderStageFlags
            : VK.VK_SHADER_STAGE_COMPUTE_BIT;
        unsafe
        {
            _ctx.DeviceApi.vkCmdPushConstants(CmdBuffer, layout, shaderStageFlags, offset, size, (void*)data);
        }
    }

    /// <inheritdoc/>
    public void PushDebugGroupLabel(ReadOnlySpan<byte> label, Color4 color)
    {
        if (!_ctx.Config.EnableDebugLabels)
        {
            return;
        }
        HxDebug.Assert(!label.IsEmpty);

        if (label.IsEmpty)
        {
            return;
        }
        unsafe
        {
            fixed (byte* pLabel = label)
            {
                VkDebugUtilsLabelEXT utilsLabel = new() { pNext = null, pLabelName = pLabel };
                color.CopyTo(utilsLabel.color, 4);
                _ctx.InstanceApi.vkCmdBeginDebugUtilsLabelEXT(CmdBuffer, &utilsLabel);
            }
        }
    }

    /// <inheritdoc/>
    public void PopDebugGroupLabel()
    {
        _ctx.InstanceApi.vkCmdEndDebugUtilsLabelEXT(CmdBuffer);
    }

    /// <inheritdoc/>
    public void ResetQueryPool(in QueryPoolHandle pool, uint firstQuery, uint queryCount)
    {
        var vkPool = _ctx.QueriesPool.Get(pool);
        HxDebug.Assert(vkPool is not null, "Query pool is null or not valid.");
        _ctx.DeviceApi.vkCmdResetQueryPool(CmdBuffer, vkPool, firstQuery, queryCount);
    }

    /// <inheritdoc/>
    public void SetBlendColor(Color4 color)
    {
        _ctx.DeviceApi.vkCmdSetBlendConstants(
            CmdBuffer,
            color.Red,
            color.Green,
            color.Blue,
            color.Alpha
        );
    }

    /// <inheritdoc/>
    public void SetDepthBias(float constantFactor, float slopeFactor, float clamp)
    {
        _ctx.DeviceApi.vkCmdSetDepthBias(CmdBuffer, constantFactor, clamp, slopeFactor);
    }

    /// <inheritdoc/>
    public void SetDepthBiasEnable(bool enable)
    {
        _ctx.DeviceApi.vkCmdSetDepthBiasEnable(CmdBuffer, enable ? VK_BOOL.True : VK_BOOL.False);
    }

    /// <inheritdoc/>
    public void TransitionToShaderReadOnly(in TextureHandle handle, ShaderStage extraDestStage)
    {
        var handles = MemoryMarshal.CreateReadOnlySpan(in handle, 1);
        TransitionToShaderReadOnly(handles, extraDestStage);
    }

    /// <inheritdoc/>
    public void TransitionToShaderReadOnly(
        ReadOnlySpan<TextureHandle> handles,
        ShaderStage extraDestStage
    )
    {
        StageAccess2 extraDestAccess = new();
        if (extraDestStage == ShaderStage.Compute)
        {
            extraDestAccess.Stage |= VkPipelineStageFlags2.ComputeShader;
        }

        foreach (var handle in handles)
        {
            var img = _ctx.TexturesPool.Get(handle);

            HxDebug.Assert(img is not null && !img.IsSwapchainImage);
            if (img is null || img.IsSwapchainImage)
            {
                _logger.LogError("Cannot transition swapchain image to shader read only layout.");
                return;
            }

            // transition only non-multisampled images - MSAA images cannot be accessed from shaders
            if (img.SampleCount != VkSampleCountFlags.Count1)
            {
                continue;
            }
            VkImageAspectFlags flags = img.GetImageAspectFlags();
            // set the result of the previous render pass
            RecordImageLayoutBeforeTransition(img);
            img.TransitionLayout(
                CmdBuffer,
                img.IsSampledImage
                    ? VK.VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL
                    : VK.VK_IMAGE_LAYOUT_GENERAL,
                new VkImageSubresourceRange(
                    flags,
                    0,
                    VK.VK_REMAINING_MIP_LEVELS,
                    0,
                    VK.VK_REMAINING_ARRAY_LAYERS
                ),
                extraDestAccess
            );
        }
    }

    /// <inheritdoc/>
    public void TransitionToRenderingLocalRead(in TextureHandle handle)
    {
        if (!_ctx.SupportsDynamicLocalRead)
        {
            throw new NotSupportedException(
                "Dynamic local read is not supported by the current context."
            );
        }
        var img = _ctx.TexturesPool.Get(handle);
        HxDebug.Assert(img is not null && !img.IsSwapchainImage);
        HxDebug.Assert(
            img!.UsageFlags.HasAllFlags(VK.VK_IMAGE_USAGE_INPUT_ATTACHMENT_BIT),
            "Input attachment texture must have VK_IMAGE_USAGE_INPUT_ATTACHMENT_BIT (lvk::TextureUsageBits_InputAttachment)"
        );

        var flags = img.GetImageAspectFlags();
        RecordImageLayoutBeforeTransition(img);
        img.TransitionLayout(
            CmdBuffer,
            VkImageLayout.RenderingLocalRead,
            new VkImageSubresourceRange(
                flags,
                0,
                VK.VK_REMAINING_MIP_LEVELS,
                0,
                VK.VK_REMAINING_ARRAY_LAYERS
            )
        );
    }

    /// <inheritdoc/>
    public bool ImageBarrier(in TextureHandle texture, ImageTransition transition)
    {
        if (!TryResolveImageTransition(transition, out var targetLayout, out var desc))
        {
            _logger.LogError(
                "ImageBarrier: undefined ImageTransition value '{TRANSITION}'. No barrier was emitted.",
                transition
            );
            return false;
        }
        return ImageBarrierCore(in texture, in desc, targetLayout);
    }

    /// <inheritdoc/>
    public bool ImageBarrier(
        in TextureHandle texture,
        in BarrierDescriptor descriptor,
        TextureLayout targetLayout
    )
    {
        return ImageBarrierCore(in texture, in descriptor, targetLayout);
    }

    /// <summary>
    /// Resolves a named <see cref="ImageTransition"/> onto its target <see cref="TextureLayout"/> and
    /// the backend-agnostic <see cref="BarrierDescriptor"/> describing the stages/access used to move
    /// the texture into that layout.
    /// </summary>
    /// <param name="transition">The named image transition to resolve.</param>
    /// <param name="target">When this method returns, the target layout for the transition.</param>
    /// <param name="desc">When this method returns, the descriptor describing the transition's stages/access.</param>
    /// <returns>
    /// <see langword="true"/> for every defined <see cref="ImageTransition"/> member; otherwise
    /// <see langword="false"/> for any value that is not a defined member.
    /// </returns>
    private static bool TryResolveImageTransition(
        ImageTransition transition,
        out TextureLayout target,
        out BarrierDescriptor desc
    )
    {
        // Source scope is conservative (all prior commands, all memory) so the transition is safe
        // regardless of how the texture was previously used; the destination scope honors the target.
        const PipelineStageFlags shaders =
            PipelineStageFlags.ComputeShader
            | PipelineStageFlags.VertexShader
            | PipelineStageFlags.FragmentShader;

        switch (transition)
        {
            case ImageTransition.ToShaderReadOnly:
                target = TextureLayout.ShaderReadOnly;
                desc = new BarrierDescriptor(
                    PipelineStageFlags.AllCommands,
                    shaders,
                    AccessFlags.MemoryRead | AccessFlags.MemoryWrite,
                    AccessFlags.ShaderRead
                );
                return true;
            case ImageTransition.ToTransferSource:
                target = TextureLayout.TransferSource;
                desc = new BarrierDescriptor(
                    PipelineStageFlags.AllCommands,
                    PipelineStageFlags.Transfer,
                    AccessFlags.MemoryRead | AccessFlags.MemoryWrite,
                    AccessFlags.TransferRead
                );
                return true;
            case ImageTransition.ToTransferDestination:
                target = TextureLayout.TransferDestination;
                desc = new BarrierDescriptor(
                    PipelineStageFlags.AllCommands,
                    PipelineStageFlags.Transfer,
                    AccessFlags.MemoryRead | AccessFlags.MemoryWrite,
                    AccessFlags.TransferWrite
                );
                return true;
            default:
                target = TextureLayout.Undefined;
                desc = default;
                return false;
        }
    }

    /// <summary>
    /// Shared image-barrier worker. Resolves the texture, transitions it from its current layout to
    /// <paramref name="targetLayout"/> using the supplied descriptor's stages/access, and updates the
    /// texture's tracked current layout.
    /// </summary>
    /// <param name="texture">The texture handle to barrier.</param>
    /// <param name="desc">The descriptor supplying the source/destination stages and access flags.</param>
    /// <param name="targetLayout">The layout to transition the texture into.</param>
    /// <returns>
    /// <see langword="true"/> when the barrier was emitted; <see langword="false"/> when the texture
    /// handle is null/invalid (in which case nothing is emitted and the current layout is unchanged).
    /// </returns>
    private bool ImageBarrierCore(
        in TextureHandle texture,
        in BarrierDescriptor desc,
        TextureLayout targetLayout
    )
    {
        var img = _ctx.TexturesPool.Get(texture);
        if (img is null || !img.Valid)
        {
            _logger.LogError(
                "ImageBarrier: texture handle '{HANDLE}' is null or invalid. No image barrier was emitted.",
                texture
            );
            return false;
        }

        // Map the backend-agnostic descriptor onto native stages/access (omit-unmapped semantics).
        // If omitting unmapped flags leaves an empty source or destination stage scope, the resulting
        // barrier would be invalid/no-op; reject it and leave the tracked layout unchanged so later
        // transitions still compute the correct old layout.
        if (!VulkanBarrierMapping.TryMap(in desc, out var mapped))
        {
            _logger.LogError(
                "ImageBarrier: descriptor for texture '{HANDLE}' produced an empty native stage scope after omitting unmapped flags "
                    + "(unmapped src stages={SRCSTAGES}, dst stages={DSTSTAGES}, src access={SRCACCESS}, dst access={DSTACCESS}). "
                    + "No image barrier was emitted and the layout is unchanged.",
                texture,
                mapped.UnmappedSrcStages,
                mapped.UnmappedDstStages,
                mapped.UnmappedSrcAccess,
                mapped.UnmappedDstAccess
            );
            return false;
        }

        // Resolve the target layout, emit the transition from the texture's current layout, then update
        // the tracked current layout so subsequent transitions compute the correct old layout.
        var newLayout = VulkanBarrierMapping.MapLayout(targetLayout);
        var aspect = img.GetImageAspectFlags();

        _ctx.ImageMemoryBarrier2(
            CmdBuffer,
            img.Image,
            new StageAccess2 { Stage = mapped.SrcStage, Access = mapped.SrcAccess },
            new StageAccess2 { Stage = mapped.DstStage, Access = mapped.DstAccess },
            img.ImageLayout,
            newLayout,
            new VkImageSubresourceRange(
                aspect,
                0,
                VK.VK_REMAINING_MIP_LEVELS,
                0,
                VK.VK_REMAINING_ARRAY_LAYERS
            )
        );
        RecordImageLayoutBeforeTransition(img);
        img.ImageLayout = newLayout;
        return true;
    }

    /// <inheritdoc/>
    public ResultCode UpdateBuffer(in BufferHandle buffer, uint bufferOffset, uint size, nint data)
    {
        HxDebug.Assert(buffer);
        HxDebug.Assert(data != IntPtr.Zero);
        HxDebug.Assert(size > 0 && size <= 65536);
        HxDebug.Assert(size % 4 == 0);
        HxDebug.Assert(bufferOffset % 4 == 0);

        var buf = _ctx.BuffersPool.Get(buffer);
        HxDebug.Assert(buf);

        if (buf is null || !buf.Valid)
        {
            _logger.LogError("UpdateBuffer failed. Buffer handle is not valid.");
            return ResultCode.InvalidState;
        }

        _ctx.BufferBarrier2(
            CmdBuffer,
            buf,
            VkPipelineStageFlags2.AllCommands,
            VkPipelineStageFlags2.Transfer
        );
        unsafe
        {
            _ctx.DeviceApi.vkCmdUpdateBuffer(CmdBuffer, buf!.VkBuffer, bufferOffset, size, (void*)data);
        }

        var dstStage = VkPipelineStageFlags2.VertexShader | VkPipelineStageFlags2.ComputeShader;

        if (buf.VkUsageFlags.HasAllFlags(VK.VK_BUFFER_USAGE_INDIRECT_BUFFER_BIT))
        {
            dstStage |= VkPipelineStageFlags2.DrawIndirect;
        }
        if (buf.VkUsageFlags.HasAllFlags(VK.VK_BUFFER_USAGE_VERTEX_BUFFER_BIT))
        {
            dstStage |= VkPipelineStageFlags2.VertexInput;
        }

        _ctx.BufferBarrier2(CmdBuffer, buf, VkPipelineStageFlags2.Transfer, dstStage);
        buf.ClearDirty();
        return ResultCode.Ok;
    }

    /// <inheritdoc/>
    public void WriteTimestamp(in QueryPoolHandle pool, uint query)
    {
        var vkPool = _ctx.QueriesPool.Get(pool);
        HxDebug.Assert(vkPool is not null, "Query pool is null or not valid.");
        _ctx.DeviceApi.vkCmdWriteTimestamp(CmdBuffer, VK.VK_PIPELINE_STAGE_BOTTOM_OF_PIPE_BIT, vkPool, query);
    }

    /// <inheritdoc/>
    public bool Barrier(in BufferHandle handle, bool force)
    {
        return Barrier(MemoryMarshal.CreateReadOnlySpan(ref Unsafe.AsRef(in handle), 1), force);
    }

    /// <inheritdoc/>
    public bool Barrier(ReadOnlySpan<BufferHandle> buffers, bool force = false)
    {
        unsafe
        {
            var barrier = new VkMemoryBarrier2();
            var validCount = 0;
            var nonShaderStages =
                VkPipelineStageFlags2.Transfer
                | VkPipelineStageFlags2.DrawIndirect
                | VkPipelineStageFlags2.VertexInput;
            var srcStage = VkPipelineStageFlags2.Host | VkPipelineStageFlags2.ComputeShader;
            for (var i = 0; i < buffers.Length; i++)
            {
                var buf = _ctx.BuffersPool.Get(buffers[i]);
                if (buf is null || !buf.Valid)
                {
                    _logger.LogError(
                        "Buffer at index {INDEX} is null or invalid. Make sure the buffer is created before binding it to the command buffer.",
                        i
                    );
                    continue;
                }
                if (!buf.IsDirty && !force && _ctx.Config.EnableLazyBufferBarrier)
                {
                    continue; // no need for a barrier if the buffer is not dirty
                }
                var dstStage =
                    VkPipelineStageFlags2.VertexShader
                    | VkPipelineStageFlags2.FragmentShader
                    | VkPipelineStageFlags2.ComputeShader;
                if (
                    buf.VkUsageFlags.HasAllFlags(VK.VK_BUFFER_USAGE_INDEX_BUFFER_BIT)
                    || buf.VkUsageFlags.HasAllFlags(VK.VK_BUFFER_USAGE_VERTEX_BUFFER_BIT)
                )
                {
                    dstStage |= VkPipelineStageFlags2.VertexInput;
                }
                if (buf.VkUsageFlags.HasAllFlags(VK.VK_BUFFER_USAGE_INDIRECT_BUFFER_BIT))
                {
                    dstStage |= VkPipelineStageFlags2.DrawIndirect;
                }
                barrier.srcStageMask |= srcStage;
                barrier.dstStageMask |= dstStage;
                if (srcStage.HasAllFlags(VkPipelineStageFlags2.Host))
                {
                    barrier.srcAccessMask |= VkAccessFlags2.HostWrite;
                }
                if (srcStage.HasAllFlags(VkPipelineStageFlags2.Transfer))
                {
                    barrier.srcAccessMask |= VkAccessFlags2.TransferWrite;
                }
                if (srcStage.HasAnyFlag(~nonShaderStages))
                {
                    barrier.srcAccessMask |= VkAccessFlags2.ShaderWrite;
                }
                if (dstStage.HasAllFlags(VkPipelineStageFlags2.Transfer))
                {
                    barrier.dstAccessMask |=
                        VkAccessFlags2.TransferRead | VkAccessFlags2.TransferWrite;
                }
                if (dstStage.HasAnyFlag(~nonShaderStages))
                {
                    barrier.dstAccessMask |= VkAccessFlags2.ShaderRead | VkAccessFlags2.ShaderWrite;
                }
                if (dstStage.HasAllFlags(VkPipelineStageFlags2.DrawIndirect))
                {
                    barrier.dstAccessMask |= VkAccessFlags2.IndirectCommandRead;
                }
                if (buf.VkUsageFlags.HasAllFlags(VkBufferUsageFlags.IndexBuffer))
                {
                    barrier.dstAccessMask |= VkAccessFlags2.IndexRead;
                    barrier.dstStageMask |= VkPipelineStageFlags2.IndexInput;
                }
                buf.ClearDirty();
                ++validCount;
            }
            if (validCount == 0)
            {
                return true;
            }
            VkDependencyInfo depInfo = new()
            {
                memoryBarrierCount = 1,
                pMemoryBarriers = &barrier,
            };
            _ctx.DeviceApi.vkCmdPipelineBarrier2(CmdBuffer, &depInfo);
        }
        return true;
    }

    /// <inheritdoc/>
    public bool Barrier(in BufferHandle buffer, BarrierPreset preset, bool force = false)
    {
        if (!BarrierPresets.TryGetDescriptor(preset, out var desc))
        {
            _logger.LogError(
                "Barrier: undefined BarrierPreset value '{PRESET}'. No barrier was emitted.",
                preset
            );
            return false;
        }
        var single = MemoryMarshal.CreateReadOnlySpan(ref Unsafe.AsRef(in buffer), 1);
        return BarrierCore(single, in desc, force);
    }

    /// <inheritdoc/>
    public bool Barrier(
        ReadOnlySpan<BufferHandle> buffers,
        BarrierPreset preset,
        bool force = false
    )
    {
        if (!BarrierPresets.TryGetDescriptor(preset, out var desc))
        {
            _logger.LogError(
                "Barrier: undefined BarrierPreset value '{PRESET}'. No barrier was emitted.",
                preset
            );
            return false;
        }
        return BarrierCore(buffers, in desc, force);
    }

    /// <inheritdoc/>
    public bool Barrier(in BufferHandle buffer, in BarrierDescriptor descriptor, bool force = false)
    {
        var single = MemoryMarshal.CreateReadOnlySpan(ref Unsafe.AsRef(in buffer), 1);
        return BarrierCore(single, in descriptor, force);
    }

    /// <inheritdoc/>
    public bool Barrier(
        ReadOnlySpan<BufferHandle> buffers,
        in BarrierDescriptor descriptor,
        bool force = false
    )
    {
        return BarrierCore(buffers, in descriptor, force);
    }

    /// <inheritdoc/>
    public bool Barrier(
        in BufferHandle buffer,
        PipelineStageFlags dstStages,
        AccessFlags dstAccess,
        bool force = false
    )
    {
        var single = MemoryMarshal.CreateReadOnlySpan(ref Unsafe.AsRef(in buffer), 1);
        // No explicit source: the per-buffer source is supplied from each buffer's tracked last write.
        return BarrierCore(
            single,
            new BarrierDescriptor(PipelineStageFlags.None, dstStages, AccessFlags.None, dstAccess),
            force
        );
    }

    /// <inheritdoc/>
    public bool Barrier(
        ReadOnlySpan<BufferHandle> buffers,
        PipelineStageFlags dstStages,
        AccessFlags dstAccess,
        bool force = false
    )
    {
        // No explicit source: the per-buffer source is supplied from each buffer's tracked last write.
        return BarrierCore(
            buffers,
            new BarrierDescriptor(PipelineStageFlags.None, dstStages, AccessFlags.None, dstAccess),
            force
        );
    }

    /// <summary>
    /// Single emission worker shared by every buffer-barrier path (preset, custom-descriptor, and the
    /// destination-only auto-sourced overloads). Resolves each handle, applies the lazy/dirty/force
    /// emit decision, maps the backend-agnostic descriptor onto native Vulkan flags, and emits the
    /// barrier.
    /// </summary>
    /// <remarks>
    /// The descriptor's source scope is optional: <see cref="TryEmitBufferBarrier"/> always unions it
    /// with each buffer's tracked last write (<see cref="VulkanBuffer.LastWriteStages"/> /
    /// <see cref="VulkanBuffer.LastWriteAccess"/>). Callers that want a purely tracked source pass
    /// <see cref="PipelineStageFlags.None"/> / <see cref="AccessFlags.None"/> as the source; callers
    /// that supply an explicit source (presets/custom descriptors) still have the tracked write folded
    /// in. Only the destination scope must be non-empty.
    /// </remarks>
    /// <param name="buffers">The buffer handles to barrier, processed in the supplied order.</param>
    /// <param name="desc">
    /// The barrier descriptor applied to every handle. <see cref="BarrierDescriptor.SrcStages"/> /
    /// <see cref="BarrierDescriptor.SrcAccess"/> may be <c>None</c> to use only the tracked source.
    /// </param>
    /// <param name="force">Whether emission is forced regardless of dirty state.</param>
    /// <returns>
    /// <see langword="true"/> when no invalid handle and no mapping failure occurred (including the empty-span
    /// case); otherwise <see langword="false"/>. Valid handles are still processed even when an earlier handle
    /// failed (partial success).
    /// </returns>
    private bool BarrierCore(
        ReadOnlySpan<BufferHandle> buffers,
        in BarrierDescriptor desc,
        bool force
    )
    {
        if (buffers.IsEmpty)
        {
            return true; // no handles, no barrier, no error (Requirement 7.5)
        }

        // The destination (consumer) scope must be specified; the source may be empty because it is
        // augmented per-buffer from the tracked last write in TryEmitBufferBarrier.
        if (desc.DstStages == PipelineStageFlags.None)
        {
            _logger.LogError(
                "Barrier: invalid destination scope (DstStages=None); the consumer pipeline stages must be non-empty. No barrier was emitted."
            );
            return false;
        }

        return TryEmitBufferBarrier(buffers, in desc, force);
    }

    /// <summary>
    /// Applies the lazy/dirty/force emit decision to multiple buffers, maps the descriptor onto native
    /// flags, emits the barrier with verbatim access masks, and clears the buffer's dirty state.
    /// Shared by every buffer-barrier path via <see cref="BarrierCore"/>.
    /// </summary>
    /// <remarks>
    /// The source scope is always unioned with the buffer's tracked last write
    /// (<see cref="VulkanBuffer.LastWriteStages"/> / <see cref="VulkanBuffer.LastWriteAccess"/>), even
    /// when the caller supplied an explicit source via a preset or custom descriptor. Unioning the
    /// recorded producer scope can only widen the source side of the dependency (it never narrows it),
    /// so the barrier always covers the buffer's actual last write and can never under-synchronize
    /// because of an incomplete caller-supplied source.
    /// </remarks>
    /// <returns>
    /// <see langword="true"/> when the handle was processed without error (emitted or legitimately
    /// skipped under lazy mode); <see langword="false"/> when mapping left an empty native stage scope.
    /// </returns>
    private bool TryEmitBufferBarrier(
        ReadOnlySpan<BufferHandle> buffers,
        in BarrierDescriptor desc,
        bool force
    )
    {
        bool succ = true;
        unsafe
        {
            var barrier = new VkMemoryBarrier2();
            var count = 0;
            for (var i = 0; i < buffers.Length; i++)
            {
                var buf = _ctx.BuffersPool.Get(buffers[i]);
                if (buf is null || !buf.Valid)
                {
                    _logger.LogError(
                        "Barrier: buffer at index {INDEX} is null or invalid. Make sure the buffer is created before adding a barrier for it.",
                        i
                    );
                    succ = false;
                    continue;
                }
                if (
                    BarrierPlanner.Decide(_ctx.Config.EnableLazyBufferBarrier, buf.IsDirty, force)
                    == BarrierEmitDecision.Skip
                )
                {
                    continue;
                }

                // Always fold the buffer's tracked last-write scope into the source, even when the caller gave
                // an explicit source. This is a safe union (widening the producer scope only) that guarantees
                // the barrier covers the actual last write.
                var effective = new BarrierDescriptor(
                    desc.SrcStages | buf.LastWriteStages,
                    desc.DstStages,
                    desc.SrcAccess | buf.LastWriteAccess,
                    desc.DstAccess
                );

                if (!VulkanBarrierMapping.TryMap(in effective, out var mapped))
                {
                    _logger.LogError(
                        "Barrier: buffer at index {INDEX} produced an empty native stage scope after omitting unmapped flags (unmapped src={SRC}, dst={DST}). No barrier was emitted for this buffer.",
                        i,
                        mapped.UnmappedSrcStages,
                        mapped.UnmappedDstStages
                    );
                    succ = false;
                    continue;
                }
                barrier.srcStageMask |= mapped.SrcStage;
                barrier.dstStageMask |= mapped.DstStage;
                barrier.srcAccessMask |= mapped.SrcAccess;
                barrier.dstAccessMask |= mapped.DstAccess;
                buf.ClearDirty();
                ++count;
            }
            if (count == 0)
            {
                return succ; // all handles were skipped under lazy mode, no error
            }
            VkDependencyInfo depInfo = new()
            {
                memoryBarrierCount = 1,
                pMemoryBarriers = &barrier,
            };

            _ctx.DeviceApi.vkCmdPipelineBarrier2(CmdBuffer, &depInfo);
        }

        return succ;
    }

    /// <inheritdoc/>
    public void SetColorWriteEnabled(ReadOnlySpan<bool> colorAttachmentStates)
    {
        unsafe
        {
            var enabled = stackalloc VkBool32[Constants.MAX_COLOR_ATTACHMENTS];
            for (int i = 0; i < colorAttachmentStates.Length; i++)
            {
                enabled[i] = colorAttachmentStates[i] ? VK_BOOL.True : VK_BOOL.False;
            }
            _ctx.DeviceApi.vkCmdSetColorWriteEnableEXT(
                CmdBuffer,
                (uint)Math.Min(colorAttachmentStates.Length, Constants.MAX_COLOR_ATTACHMENTS),
                enabled
            );
        }
    }

    /// <inheritdoc/>
    public void CopyTextureToBuffer(
        in TextureHandle src,
        in BufferHandle dst,
        size_t bufferOffset,
        Offset3D srcOffset,
        Dimensions extent,
        TextureLayers layers
    )
    {
        var img = _ctx.TexturesPool.Get(src);
        var buf = _ctx.BuffersPool.Get(dst);

        HxDebug.Assert(img is not null && img.Valid, "Source texture is null or invalid.");
        HxDebug.Assert(buf is not null && buf.Valid, "Destination buffer is null or invalid.");

        if (img is null || !img.Valid || buf is null || !buf.Valid)
        {
            _logger.LogError(
                "CopyTextureToBuffer: source texture or destination buffer is invalid."
            );
            return;
        }

        VkImageSubresourceRange range = new()
        {
            aspectMask = img.GetImageAspectFlags(),
            baseMipLevel = layers.MipLevel,
            levelCount = 1,
            baseArrayLayer = layers.Layer,
            layerCount = layers.NumLayers,
        };

        _ctx.ImageMemoryBarrier2(
            CmdBuffer,
            img.Image,
            new StageAccess2
            {
                Stage = VkPipelineStageFlags2.AllCommands,
                Access = VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite,
            },
            new StageAccess2
            {
                Stage = VkPipelineStageFlags2.Transfer,
                Access = VkAccessFlags2.TransferRead,
            },
            img.ImageLayout,
            VK.VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,
            range
        );

        // Order the upcoming transfer write after any prior use of the destination buffer
        // (avoids WAR/WAW hazards with earlier reads/writes).
        _ctx.BufferBarrier2Explicit(
            CmdBuffer,
            buf,
            VkPipelineStageFlags2.AllCommands,
            VkPipelineStageFlags2.Transfer,
            VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite,
            VkAccessFlags2.TransferWrite
        );

        unsafe
        {
            VkBufferImageCopy copy = new()
            {
                bufferOffset = bufferOffset,
                bufferRowLength = 0,
                bufferImageHeight = 0,
                imageSubresource = new VkImageSubresourceLayers
                {
                    aspectMask = range.aspectMask,
                    mipLevel = layers.MipLevel,
                    baseArrayLayer = layers.Layer,
                    layerCount = layers.NumLayers,
                },
                imageOffset = new VkOffset3D(srcOffset.X, srcOffset.Y, srcOffset.Z),
                imageExtent = new VkExtent3D(extent.Width, extent.Height, extent.Depth),
            };

            _ctx.DeviceApi.vkCmdCopyImageToBuffer(
                CmdBuffer,
                img.Image,
                VK.VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,
                buf.VkBuffer,
                1,
                &copy
            );
        }

        _ctx.ImageMemoryBarrier2(
            CmdBuffer,
            img.Image,
            new StageAccess2
            {
                Stage = VkPipelineStageFlags2.Transfer,
                Access = VkAccessFlags2.TransferRead,
            },
            new StageAccess2
            {
                Stage = VkPipelineStageFlags2.AllCommands,
                Access = VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite,
            },
            VK.VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,
            img.ImageLayout,
            range
        );

        // Make the transfer write to the destination buffer available/visible to its consumer.
        // For HostVisible readback this must reach the Host stage with HostRead access, otherwise
        // a subsequent CPU map can observe stale data. AllCommands/MemoryRead also covers any
        // later GPU read of the buffer.
        _ctx.BufferBarrier2Explicit(
            CmdBuffer,
            buf,
            VkPipelineStageFlags2.Transfer,
            VkPipelineStageFlags2.Host | VkPipelineStageFlags2.AllCommands,
            VkAccessFlags2.TransferWrite,
            VkAccessFlags2.HostRead | VkAccessFlags2.MemoryRead
        );
        buf.ClearDirty();
    }

    /// <inheritdoc/>
    public void SetColorWriteEnabled(bool c0, bool c1, bool c2, bool c3)
    {
        unsafe
        {
            VkBool32* enabled =
                stackalloc VkBool32[4] {
                    c0 ? VK_BOOL.True : VK_BOOL.False,
                    c1 ? VK_BOOL.True : VK_BOOL.False,
                    c2 ? VK_BOOL.True : VK_BOOL.False,
                    c3 ? VK_BOOL.True : VK_BOOL.False,
                };
            _ctx.DeviceApi.vkCmdSetColorWriteEnableEXT(CmdBuffer, 4, enabled);
        }
    }

    /// <inheritdoc/>
    public void SetCheckpointMarker(ReadOnlySpan<byte> label)
    {
        HxDebug.Assert(!label.IsEmpty);
        if (label.IsEmpty)
        {
            return;
        }
        if (_ctx.CheckpointType == CheckpointType.None)
        {
            return;
        }
        unsafe
        {
            // The driver only keeps the pointer, which is read after the device was lost
            byte* marker = System.Text.Encoding.UTF8.GetString(label).ToVkUtf8ReadOnlyString();
            _ctx.DeviceApi.vkCmdSetCheckpointNV(CmdBuffer, marker);
        }
    }

    private void ResetStates()
    {
        _imageLayoutTracker.Commit();
        DrawCallCount = 0;
        DispatchCallCount = 0;
        LastPipelineBound = VkPipeline.Null;
        CurrentPipelineGraphics = RenderPipelineHandle.Null;
        CurrentPipelineCompute = ComputePipelineHandle.Null;
    }

    private void Dispose(bool disposing)
    {
        if (!_disposedValue)
        {
            if (disposing)
            {
                unsafe
                {
                    // lifetimes of all VkFence objects are managed explicitly we do not use deferredTask() for them
                    _ctx.DeviceApi.vkDestroyFence(Fence, null);
                    _ctx.DeviceApi.vkDestroySemaphore(Semaphore, null);
                    var cmdBuf = _cmdBufAllocated;
                    _ctx.DeviceApi.vkFreeCommandBuffers(_commandPool, 1, &cmdBuf);
                }
            }

            // TODO: free unmanaged resources (unmanaged objects) and override finalizer
            // TODO: set large fields to null
            _disposedValue = true;
        }
    }

    // // TODO: override finalizer only if 'Dispose(bool disposing)' has code to free unmanaged resources
    // ~CommandBuffer()
    // {
    //     // Do not change this code. Put cleanup code in 'Dispose(bool disposing)' method
    //     Dispose(disposing: false);
    // }

    public void Dispose()
    {
        // Do not change this code. Put cleanup code in 'Dispose(bool disposing)' method
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }
}

/// <summary>
/// Tracks the initial CPU-side <see cref="VulkanImage.ImageLayout"/> of every image transitioned
/// while encoding a command buffer, allowing rejected submissions to roll back layout state so
/// subsequent submissions emit valid barriers.
/// </summary>
internal sealed class ImageLayoutRollbackTracker
{
    private readonly Dictionary<VulkanImage, VkImageLayout> _initialLayouts = new();

    internal int Count => _initialLayouts.Count;

    public void RecordBeforeTransition(VulkanImage image)
    {
        _initialLayouts.TryAdd(image, image.ImageLayout);
    }

    public void Rollback()
    {
        foreach (var (image, initialLayout) in _initialLayouts)
        {
            image.ImageLayout = initialLayout;
        }
        _initialLayouts.Clear();
    }

    public void Commit()
    {
        _initialLayouts.Clear();
    }
}
