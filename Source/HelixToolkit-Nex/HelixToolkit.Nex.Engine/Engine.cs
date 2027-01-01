namespace HelixToolkit.Nex.Engine;

/// <summary>
/// Top-level coordinator for the 3D rendering engine.
/// <para>
/// Owns and manages the shared rendering infrastructure:
/// <list type="number">
/// <item><see cref="IContext"/> — GPU abstraction (created externally, resolved via DI)</item>
/// <item><see cref="IResourceManager"/> — geometry, material, and shader pools</item>
/// <item><see cref="Renderer"/> — collection of <see cref="RenderNode"/>s</item>
/// <item><see cref="RenderGraph"/> — DAG of render passes with automatic dependency resolution</item>
/// </list>
/// </para>
/// <para>
/// <b>Per-viewport state</b> is held in <see cref="RenderContext"/> instances, created via
/// <see cref="CreateRenderContext"/>. Each render context owns its own resource set, window
/// size, camera, and statistics — enabling multi-viewport rendering with a single engine.
/// </para>
/// <para>
/// <b>Scene data</b> is decoupled from the engine. A <see cref="WorldDataProvider"/> (or any
/// <see cref="IRenderDataProvider"/>) is passed to <see cref="Render"/> or
/// <see cref="RenderOffscreen"/> each frame.
/// </para>
/// <para>
/// <b>Usage pattern — single viewport:</b>
/// <code>
/// var engine = new Engine(config);
/// engine.AddNode(new PrepareNode());
/// engine.AddNode(new DepthPassNode());
/// engine.AddNode(new ForwardPlusOpaqueNode());
/// engine.Initialize();
///
/// var viewport = engine.CreateRenderContext();
/// viewport.Initialize();
/// var worldData = new WorldDataProvider(config.Services);
/// worldData.Initialize();
///
/// // In game loop:
/// viewport.WindowSize = new Size(width, height);
/// viewport.CameraParams = camera.ToCameraParams(aspectRatio);
/// engine.Render(viewport, worldData);
/// </code>
/// </para>
/// <para>
/// <b>Usage pattern — multi-viewport:</b>
/// <code>
/// var mainViewport = engine.CreateRenderContext();
/// var previewViewport = engine.CreateRenderContext();
/// mainViewport.Initialize();
/// previewViewport.Initialize();
///
/// // Render main scene to swapchain
/// mainViewport.CameraParams = mainCamera.ToCameraParams(mainAspect);
/// engine.Render(mainViewport, worldData);
///
/// // Render preview at different resolution
/// previewViewport.WindowSize = new Size(256, 256);
/// previewViewport.CameraParams = previewCamera.ToCameraParams(1f);
/// var cmdBuf = engine.RenderOffscreen(previewViewport, worldData);
/// context.Submit(cmdBuf, TextureHandle.Null);
/// </code>
/// </para>
/// </summary>
public partial class Engine : Initializable
{
    private static readonly ILogger _logger = LogManager.Create<Engine>();

    private readonly IInitializable[] _initializables;

    private readonly SubmitHandle[] _submitHandles = new SubmitHandle[
        (int)GraphicsSettings.MaxFrameInFlight
    ];

    /// <summary>
    /// Outstanding picking readbacks keyed by Request Id. An entry is inserted when a request is
    /// accepted (<see cref="CreatePickingRequest"/>), updated with its copy's submit handle in
    /// <see cref="Submit(ICommandBuffer, in TextureHandle)"/>, and removed once its result has
    /// been delivered in <see cref="BeginFrame()"/>. Keying by Request Id avoids the modular-arithmetic
    /// collisions of the old fixed-size ring and lets multiple requests be in flight concurrently.
    /// </summary>
    private readonly Dictionary<uint, PendingPicking> _pendingPickings = [];

    /// <summary>
    /// The Request Ids whose picking copies were recorded into the current frame's command buffer
    /// (via <see cref="PickingContext.SendCommand"/>) and are awaiting the submit handle produced
    /// by the next <see cref="Submit(ICommandBuffer, in TextureHandle)"/>. Cleared once the handle
    /// has been paired with each request.
    /// </summary>
    private readonly FastList<uint> _pickingReqIdsPerFrame = [];
    private readonly FastList<uint> _droppedPickings = [];
    private readonly List<PendingPicking> _finishedPickings = [];

    private uint _frameIndex = 0;
    private bool _frameBegun = false;

    private readonly FrameClock _frameClock = new();

    /// <summary>
    /// Gets the number of <see cref="BeginFrame()"/> calls. If a UI host renders each viewport separately,
    /// it advances once per viewport. Use <see cref="Frame"/> to identify the displayed frame.
    /// </summary>
    public uint FrameIndex => _frameIndex;

    /// <summary>
    /// Gets the current displayed frame, which all viewports of the same display refresh share. Compare
    /// its <see cref="FrameInfo.Id"/> to update a scene once per frame.
    /// </summary>
    public FrameInfo Frame => _frameClock.Current;

    /// <summary>
    /// Gets the id of this engine, which is unique within the process unless engines share a
    /// <see cref="Engine.ResourceManager"/>. It is part of the name of the default event channel, for
    /// example <c>Engine-1</c>, so log messages can be matched to an engine.
    /// </summary>
    public int Id { get; }

    /// <summary>
    /// Gets the GPU graphics context.
    /// </summary>
    public IContext Context { get; }

    /// <summary>
    /// Gets the engine configuration.
    /// </summary>
    public EngineConfig Config { get; }

    /// <summary>
    /// Gets the shared resource manager for geometries, materials, and shaders.
    /// </summary>
    public IResourceManager ResourceManager { get; }

    /// <summary>
    /// Gets the event channel of this engine. No other engine sees or dispatches its events. They are
    /// dispatched by <see cref="ProcessEvents"/>, which <see cref="BeginFrame()"/> calls.
    /// </summary>
    public EventChannel Events => ResourceManager.Events;

    /// <summary>
    /// Gets the renderer that owns all <see cref="RenderNode"/>s.
    /// </summary>
    public Renderer Renderer { get; }

    /// <summary>
    /// Gets the render graph that defines the pass execution order.
    /// </summary>
    public RenderGraph RenderGraph { get; }

    /// <summary>
    /// Gets the shader hot reload of this engine, or <c>null</c> if it is not enabled.
    /// </summary>
    public ShaderHotReload? ShaderHotReload { get; private set; }

    public override string Name => nameof(Engine);

    /// <summary>
    /// Creates a new engine instance.
    /// <para>
    /// The <paramref name="config"/> must provide an <see cref="IServiceProvider"/> with at least
    /// an <see cref="IContext"/> registration. An <see cref="IResourceManager"/> registration is
    /// optional — if absent, a default <see cref="ResourceManager"/> is created automatically.
    /// </para>
    /// </summary>
    /// <param name="config">Engine configuration containing the DI service provider.</param>
    public Engine(EngineConfig config)
    {
        Config = config;
        Context = Config.Services.GetRequiredService<IContext>();
        ResourceManager =
            Config.Services.GetService<IResourceManager>() ?? new ResourceManager(Config.Services);
        Id = ResourceManager is ResourceManager resources
            ? resources.EngineId
            : Nex.Engine.ResourceManager.NextEngineId();
        _tracerName = $"{nameof(Engine)}-{Id}";
        _logger.LogInformation(
            "Created engine {ID} with event channel '{CHANNEL}'.",
            Id,
            Events.Name
        );

        Renderer = new Renderer(Config.Services);
        RenderGraph = new RenderGraph();

        // Initialization order matters: Renderer → RenderGraph.
        // Teardown runs in reverse order.
        _initializables = [Renderer, RenderGraph, ResourceManager];
    }

    protected override ResultCode OnInitializing()
    {
        for (var i = 0; i < _initializables.Length; ++i)
        {
            ResultCode ret = _initializables[i].Initialize();
            if (ret != ResultCode.Ok)
            {
                _logger.LogError(
                    "Failed to initialize '{Name}'. Result: {Result}",
                    _initializables[i].Name,
                    ret
                );
                return ret;
            }
        }
        return ResultCode.Ok;
    }

    protected override ResultCode OnTearingDown()
    {
        // Dispose the engine-hosted gizmo service first, stopping tracking of every gizmo it owned
        // (Requirement 4.2). Done before node teardown so component removals run against a live world.
        TeardownGizmoService();
        ShaderHotReload?.Dispose();
        ShaderHotReload = null;

        for (var i = _initializables.Length - 1; i >= 0; --i)
        {
            ResultCode ret = _initializables[i].Teardown();
            if (ret != ResultCode.Ok)
            {
                _logger.LogError(
                    "Failed to tear down '{Name}'. Result: {Result}",
                    _initializables[i].Name,
                    ret
                );
                return ret;
            }
        }
        return ResultCode.Ok;
    }

    /// <inheritdoc/>
    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing)
        {
            // Still active if the engine was never initialized, since there is no teardown then
            ShaderHotReload?.Dispose();
            ShaderHotReload = null;
        }
    }

    /// <summary>
    /// Creates a new <see cref="RenderContext"/> configured for this engine.
    /// <para>
    /// Each render context holds its own per-viewport state: window size, camera parameters,
    /// render statistics, and a <see cref="RenderGraphResourceSet"/> that manages resolution-dependent
    /// GPU resources (depth buffers, color targets, etc.).
    /// </para>
    /// <para>
    /// The caller owns the returned context and must call <see cref="Initializable.Initialize"/>
    /// before use and <see cref="Initializable.Teardown"/> (or <c>Dispose</c>) when done.
    /// </para>
    /// </summary>
    /// <returns>A new, uninitialized render context.</returns>
    public RenderContext CreateRenderContext()
    {
        var renderContext = new RenderContext(Config.Services);
        return renderContext;
    }

    /// <summary>
    /// Creates a new <see cref="WorldDataProvider"/> configured for this engine.
    /// <para>
    /// Each world data provider owns its own <see cref="World"/> and manages the ECS-to-GPU
    /// data pipeline (mesh draws, lights, materials). Multiple providers can coexist,
    /// enabling multi-scene rendering with a single engine.
    /// </para>
    /// <para>
    /// The caller owns the returned provider and must call <see cref="WorldDataProvider.Initialize"/>
    /// before use and <see cref="WorldDataProvider.Dispose"/> when done.
    /// </para>
    /// </summary>
    /// <returns>A new, uninitialized world data provider.</returns>
    public WorldDataProvider CreateWorldDataProvider()
    {
        return new WorldDataProvider(Config.Services);
    }

    /// <summary>
    /// Adds a <see cref="RenderNode"/> to the renderer and registers its passes in the render graph.
    /// <para>
    /// Must be called <b>before</b> <see cref="Initializable.Initialize"/>. Nodes added after
    /// initialization will be set up immediately but will also mark the render graph dirty,
    /// causing a recompile on the next <see cref="Render"/> call.
    /// </para>
    /// </summary>
    /// <param name="name">The render node name if different from <see cref="RenderNode.Name"/></param>
    /// <param name="node">The render node to add.</param>
    /// <returns><c>true</c> if the node was added successfully.</returns>
    public bool AddNode(string name, RenderNode node)
    {
        if (!Renderer.AddNode(name, node))
        {
            return false;
        }
        node.AddToGraph(RenderGraph);
        return true;
    }

    /// <summary>
    /// Adds a <see cref="RenderNode"/> to the renderer and registers its passes in the render graph.
    /// <para>
    /// Must be called <b>before</b> <see cref="Initializable.Initialize"/>. Nodes added after
    /// initialization will be set up immediately but will also mark the render graph dirty,
    /// causing a recompile on the next <see cref="Render"/> call.
    /// </para>
    /// </summary>
    /// <param name="node">The render node to add.</param>
    /// <returns><c>true</c> if the node was added successfully.</returns>
    public bool AddNode(RenderNode node)
    {
        return AddNode(node.Name, node);
    }

    /// <summary>
    /// Removes a <see cref="RenderNode"/> from the renderer and marks the render graph dirty.
    /// </summary>
    /// <param name="node">The render node to remove.</param>
    public void RemoveNode(RenderNode node)
    {
        Renderer.RemoveNode(node);
        RenderGraph.RemovePass(node.Name);
    }

    /// <summary>
    /// Attempts to retrieve a render node by its name.
    /// </summary>
    /// <param name="name">The name of the render node to retrieve. Cannot be <see langword="null"/> or empty.</param>
    /// <param name="node">When this method returns, contains the <see cref="RenderNode"/> associated with the specified name, if the
    /// render node is found; otherwise, <see langword="null"/>.</param>
    /// <returns><see langword="true"/> if a render node with the specified name is found; otherwise, <see langword="false"/>.</returns>
    public bool TryGetRenderNode(string name, out RenderNode? node)
    {
        return Renderer.TryGetRenderNode(name, out node);
    }

    /// <summary>
    /// Attempts to retrieve a render node by its name and cast it to <typeparamref name="T"/>.
    /// </summary>
    /// <typeparam name="T">The expected concrete type of the render node.</typeparam>
    /// <param name="name">The name of the render node to retrieve.</param>
    /// <param name="node">When this method returns, contains the typed render node if found and the type matches; otherwise, <see langword="null"/>.</param>
    /// <returns><see langword="true"/> if a render node with the specified name and type is found; otherwise, <see langword="false"/>.</returns>
    public bool TryGetRenderNode<T>(string name, out T? node)
        where T : RenderNode
    {
        if (Renderer.TryGetRenderNode(name, out var rawNode) && rawNode is T typed)
        {
            node = typed;
            return true;
        }
        node = null;
        return false;
    }

    /// <summary>
    /// Returns the first render node of type <typeparamref name="T"/>, or <see langword="null"/>
    /// if no matching node is registered.
    /// <para>
    /// This is a convenience overload for ImGui debug panels and runtime tweaking where the
    /// caller knows only the node type, not its string name. The result can be cached once
    /// and reused across frames since nodes are stable after initialization.
    /// </para>
    /// <para>
    /// <b>Example — ImGui slider for light culling:</b>
    /// <code>
    /// // Cache once (e.g., in a field):
    /// _opaqueNode ??= engine.GetRenderNode&lt;ForwardPlusOpaqueNode&gt;();
    ///
    /// // Every frame in ImGui:
    /// if (_opaqueNode is not null)
    /// {
    ///     var useLc = _opaqueNode.UseLightCulling;
    ///     ImGui.Checkbox("Light Culling", ref useLc);
    ///     _opaqueNode.UseLightCulling = useLc;
    /// }
    /// </code>
    /// </para>
    /// </summary>
    /// <typeparam name="T">The concrete <see cref="RenderNode"/> type to find.</typeparam>
    /// <returns>The first matching node, or <see langword="null"/>.</returns>
    public T? GetRenderNode<T>()
        where T : RenderNode
    {
        foreach (var node in Renderer.RenderNodes)
        {
            if (node is T typed)
            {
                return typed;
            }
        }
        return null;
    }

    /// <summary>
    /// Returns the first post-effect of type <typeparamref name="T"/> from the
    /// <see cref="PostEffectsNode"/>, or <see langword="null"/> if the engine has no
    /// <see cref="PostEffectsNode"/> or no matching effect is registered.
    /// <para>
    /// This is a convenience shortcut for ImGui debug panels. Cache the result once
    /// and reuse it across frames — effects are stable after initialization.
    /// </para>
    /// <para>
    /// <b>Example — ImGui controls for bloom:</b>
    /// <code>
    /// _bloom ??= engine.GetPostEffect&lt;Bloom&gt;();
    /// if (_bloom is not null)
    /// {
    ///     var threshold = _bloom.Threshold;
    ///     ImGui.SliderFloat("Bloom Threshold", ref threshold, 0f, 2f);
    ///     _bloom.Threshold = threshold;
    ///
    ///     var intensity = _bloom.Intensity;
    ///     ImGui.SliderFloat("Bloom Intensity", ref intensity, 0f, 10f);
    ///     _bloom.Intensity = intensity;
    /// }
    /// </code>
    /// </para>
    /// </summary>
    /// <typeparam name="T">The concrete <see cref="PostEffect"/> type to find.</typeparam>
    /// <returns>The first matching effect, or <see langword="null"/>.</returns>
    public T? GetPostEffect<T>()
        where T : PostEffect
    {
        var postEffectsNode = GetRenderNode<PostEffectsNode>();
        return postEffectsNode?.GetEffect<T>();
    }

    /// <summary>
    /// Prepares the engine for a new frame. This should be called once per frame before any rendering.
    /// Every call starts a new displayed <see cref="Frame"/>.
    /// </summary>
    /// <returns>The current frame index, which can be used for frame-synced operations like picking.</returns>
    public uint BeginFrame()
    {
        _frameClock.Advance();
        return BeginFrameCore();
    }

    /// <summary>
    /// Prepares the engine to render and submit one of several viewports that a UI host draws separately.
    /// Calls with the same composition time belong to the same displayed <see cref="Frame"/>. A slightly
    /// older time, from a viewport that renders late, belongs to the current one.
    /// </summary>
    /// <param name="compositionTime">
    /// The time that the UI framework passes to all viewports of a display refresh, for example
    /// <c>RenderingEventArgs.RenderingTime</c>.
    /// </param>
    /// <returns>The current frame index, which can be used for frame-synced operations like picking.</returns>
    public uint BeginFrame(TimeSpan compositionTime)
    {
        _frameClock.Advance(compositionTime);
        return BeginFrameCore();
    }

    private uint BeginFrameCore()
    {
        _tracer = TracerFactory.GetTracer(_tracerName); // Tracing may be enabled at any time
        using var scope = _tracer.BeginScope(nameof(BeginFrame));
        ++_frameIndex;
        TraceFrame();
        var frameIndex = _frameIndex % GraphicsSettings.MaxFrameInFlight;

        // (a) Frame pacing: wait on the submit handle of the frame that previously occupied this
        // ring slot, exactly as before. This is independent of any pending picking readback.
        var currHandle = _submitHandles[frameIndex];
        if (!currHandle.Empty)
        {
            using var wait = _tracer.BeginScope("WaitForGpu");
            Context.Wait(currHandle);
        }

        CancelRecordedPickings(); // The caller discarded the last frame
        ProcessPickingResults();
        ClearHighlightOfLeftViewport();
        ProcessEvents();
        ShaderHotReload?.Update();

        _frameBegun = true;
        return frameIndex;
    }

    /// <summary>
    /// Dispatches the queued events of this engine, and those of the process-wide
    /// <see cref="EventBus.Instance"/>, on the calling thread.
    /// </summary>
    public void ProcessEvents()
    {
        ResourceManager.ProcessEvents();
        EventBus.Instance.ProcessEvents();
    }

    /// <summary>
    /// Reads the built-in shaders from their source files and applies changes to them while the
    /// application runs. Use it during development only. Prefer
    /// <see cref="EngineBuilder.WithShaderHotReload"/>: pipelines that already exist are only rebuilt
    /// once one of their files is saved.
    /// </summary>
    /// <param name="sourceDirectory">
    /// The <c>HelixToolkit.Nex.Shaders</c> project directory. If <c>null</c>, it is searched in the
    /// parent directories of the application.
    /// </param>
    /// <returns>
    /// <c>false</c> if the directory was not found. The embedded shaders are used in this case.
    /// </returns>
    public bool EnableShaderHotReload(string? sourceDirectory = null)
    {
        if (ShaderHotReload is not null)
        {
            return true;
        }
        var directory = sourceDirectory ?? ShaderSources.FindSourceDirectory();
        if (directory is null || !Directory.Exists(directory))
        {
            _logger.LogWarning(
                "Shader hot reload is not available: source directory '{DIRECTORY}' not found.",
                directory ?? "HelixToolkit.Nex.Shaders"
            );
            return false;
        }
        ShaderHotReload = new ShaderHotReload(this, directory);
        return true;
    }

    private void EnsureResources(RenderContext context)
    {
        RenderGraph.EnsureResources(context);
    }

    /// <summary>
    /// Executes a full render frame: acquires the swapchain texture, executes the render
    /// graph, and presents. Does nothing if there is no swapchain texture, for example while the
    /// window is minimized.
    /// </summary>
    /// <param name="renderContext">
    /// The per-viewport render context (camera, window size, resource set). Created via
    /// <see cref="CreateRenderContext"/>. The engine does not own this object.
    /// </param>
    /// <param name="dataProvider">
    /// The data provider that feeds scene data (meshes, lights, materials) for this frame.
    /// Typically a <see cref="WorldDataProvider"/> instance. The engine does not own or
    /// dispose this object.
    /// </param>
    public void Render(RenderContext renderContext, IRenderDataProvider dataProvider)
    {
        var target = Context.GetCurrentSwapchainTexture();
        if (target.Empty)
        {
            return;
        }
        var cmdBuf = RenderOffscreen(renderContext, dataProvider, target, null);
        Submit(cmdBuf, renderContext.FinalOutputTexture);
    }

    /// <summary>
    /// Executes the render graph into an offscreen target without presenting.
    /// Returns the <see cref="ICommandBuffer"/> so the caller can record additional
    /// work (e.g., an ImGui composite pass) before submitting.
    /// </summary>
    /// <param name="renderContext">
    /// The per-viewport render context (camera, window size, resource set). Created via
    /// <see cref="CreateRenderContext"/>. The engine does not own this object.
    /// </param>
    /// <param name="dataProvider">
    /// The data provider that feeds scene data (meshes, lights, materials) for this frame.
    /// Typically a <see cref="WorldDataProvider"/> instance. The engine does not own or
    /// dispose this object.
    /// </param>
    /// <param name="target">The offscreen render target.</param>
    /// <param name="commandBuffer">Optional command buffer to record into. If <c>null</c>, a new command buffer is created.
    /// If this method throws, the command buffer has been discarded and must not be submitted.</param>
    /// <returns>The command buffer with recorded render graph commands.</returns>
    public ICommandBuffer RenderOffscreen(
        RenderContext renderContext,
        IRenderDataProvider dataProvider,
        TextureHandle target,
        ICommandBuffer? commandBuffer = null
    )
    {
        using var scope = _tracer.BeginScope(nameof(RenderOffscreen));
        var cmd = commandBuffer;
        try
        {
            EnsureResources(renderContext);
            renderContext.Data = dataProvider;
            renderContext.FinalOutputTexture = target;
            renderContext.Frame = Frame;
            if (renderContext.FrameIndex != FrameIndex)
            {
                renderContext.PickingContext.BeginFrame();
            }
            cmd = Renderer.Render(renderContext, RenderGraph, cmd);
            if (renderContext.IsFrameSkipped)
            {
                // The entity ids are those of an earlier frame
                renderContext.PickingContext.DropPending(_droppedPickings);
            }
            else
            {
                CreateHoverHighlightRequest(renderContext);
                var frameSlot = (int)(FrameIndex % GraphicsSettings.MaxFrameInFlight);
                renderContext.PickingContext.SendCommand(
                    cmd,
                    renderContext,
                    frameSlot,
                    _pickingReqIdsPerFrame,
                    _droppedPickings
                );
            }
            ForgetDroppedPickings();
            renderContext.FrameIndex = FrameIndex;
            TraceWorld(dataProvider);
            return cmd;
        }
        catch
        {
            _tracer.TraceMarker("RenderFailed");
            if (cmd is not null)
            {
                Context.Discard(cmd);
                CancelRecordedPickings();
            }
            throw;
        }
    }

    /// <summary>
    /// Executes the render graph into an offscreen target without presenting.
    /// Returns the <see cref="ICommandBuffer"/> so the caller can record additional
    /// work (e.g., an ImGui composite pass) before submitting.
    /// </summary>
    /// <param name="renderContext"></param>
    /// <param name="dataProvider"></param>
    /// <param name="targetName"></param>
    /// <param name="commandBuffer"></param>
    /// <returns></returns>
    public ICommandBuffer RenderOffscreen(
        RenderContext renderContext,
        IRenderDataProvider dataProvider,
        string targetName,
        ICommandBuffer? commandBuffer = null
    )
    {
        try
        {
            EnsureResources(renderContext);
            if (!renderContext.ResourceSet.TryGetTexture(targetName, out var handle))
            {
                _logger.LogError(
                    "RenderOffscreen failed: target texture '{TargetName}' was not found in the render context resource set.",
                    targetName
                );
                throw new InvalidOperationException(
                    $"RenderOffscreen target texture '{targetName}' was not found."
                );
            }
            return RenderOffscreen(renderContext, dataProvider, handle, commandBuffer);
        }
        catch
        {
            if (commandBuffer is not null)
            {
                Context.Discard(commandBuffer);
                CancelRecordedPickings();
            }
            throw;
        }
    }

    /// <summary>
    /// Submits a command buffer for execution on the GPU.
    /// </summary>
    /// <param name="commandBuffer">The command buffer to submit.</param>
    /// <param name="present">Optional texture to present to the swapchain. Use <see cref="TextureHandle.Null"/> for no presentation.</param>
    /// <returns>A <see cref="SubmitHandle"/> that can be used to wait for completion.</returns>
    public void Submit(ICommandBuffer commandBuffer, in TextureHandle present)
    {
        Submit(commandBuffer, present, default);
    }

    /// <summary>
    /// Submits a command buffer for execution on the GPU.
    /// </summary>
    /// <param name="commandBuffer">The command buffer to submit.</param>
    /// <param name="present">Optional texture to present to the swapchain. Use <see cref="TextureHandle.Null"/> for no presentation.</param>
    /// <param name="syncInfo">Keyed mutex synchronization information.</param>
    /// <returns></returns>
    public void Submit(
        ICommandBuffer commandBuffer,
        in TextureHandle present,
        KeyedMutexSyncInfo syncInfo
    )
    {
        if (!_frameBegun)
        {
            throw new InvalidOperationException(
                "Submit called before BeginFrame. Please call BeginFrame at the start of each frame."
            );
        }
        using var scope = _tracer.BeginScope(nameof(Submit));
        _tracer.TraceEvent("RecordedPickings", _pickingReqIdsPerFrame.Count);
        var frameIndex = _frameIndex % GraphicsSettings.MaxFrameInFlight;
        SubmitHandle submitHandle;
        try
        {
            submitHandle = Context.Submit(commandBuffer, present, syncInfo);
        }
        catch
        {
            _tracer.TraceMarker("SubmitFailed");
            CancelRecordedPickings();
            throw;
        }
        _submitHandles[frameIndex] = submitHandle;
        if (submitHandle.Empty)
        {
            _tracer.TraceMarker("NothingSubmitted");
            CancelRecordedPickings(); // Nothing was submitted, for example without a swapchain image
        }

        // If a picking copy was recorded into this command buffer, pair the request's pending
        // readback with the exact submit handle under which the copy was just submitted. Keyed by
        // request id (consistent with the staging buffer), so BeginFrame waits on this handle
        // before reading that request's result.
        foreach (var requestId in _pickingReqIdsPerFrame)
        {
            if (
                _pendingPickings.TryGetValue(requestId, out var pending)
                && pending.IsValid
                && pending.Id == requestId
            )
            {
                _pendingPickings[requestId] = pending.WithSubmitHandle(submitHandle);
            }
        }
        _pickingReqIdsPerFrame.Clear();

        _frameBegun = false;
    }

    /// <summary>
    /// Waits for the GPU work submitted during the current frame to complete without draining
    /// older frames. Use this when the current frame's output must be consumed by another API
    /// before the next submit, while preserving the other frames' in-flight work.
    /// </summary>
    public void WaitForLastSubmit()
    {
        var frameIndex = _frameIndex % GraphicsSettings.MaxFrameInFlight;
        var handle = _submitHandles[frameIndex];
        if (!handle.Empty)
        {
            Context.Wait(handle);
            _submitHandles[frameIndex] = default;
        }
    }

    /// <summary>
    /// Waits for all in-flight GPU work submitted by this engine to complete. This is primarily
    /// used for cleanup and ensuring that all GPU operations have finished before shutting down.
    /// </summary>
    public void WaitForIdle()
    {
        for (var i = 0; i < _submitHandles.Length; ++i)
        {
            var handle = _submitHandles[i];
            if (!handle.Empty)
            {
                Context.Wait(handle);
            }
            _submitHandles[i] = default;
        }
    }
}
