using HelixToolkit.Nex.Rendering.ComputeNodes;

namespace HelixToolkit.Nex.Rendering;

public class Renderer(IServiceProvider serviceProvider) : Initializable
{
    private static readonly ILogger _logger = LogManager.Create<Renderer>();
    private readonly Dictionary<string, RenderNode> _renderers = [];
    private readonly FastList<RenderStage> _renderSequence = [
        RenderStage.Prepare,
        RenderStage.SubmitFlag,
        RenderStage.Opaque,
        RenderStage.Particle,
        RenderStage.Transparent,
        RenderStage.SubmitFlag,
        RenderStage.PostProcess,
        RenderStage.Bloom,
        RenderStage.ToneMap,
        RenderStage.AntiAliasing,
        RenderStage.Billboard,
        RenderStage.Overlay,
        RenderStage.Output,
        ];

    public IServiceProvider Services { get; } = serviceProvider;

    public IResourceManager ResourceManager { get; } =
        serviceProvider.GetRequiredService<IResourceManager>();

    public IContext Context => ResourceManager.Context;
    public IShaderRepository ShaderRepository => ResourceManager.ShaderRepository;

    /// <summary>
    /// Gets the formats of the render targets shared by the render nodes and materials.
    /// </summary>
    public RenderTargetFormats RenderTargetFormats => ResourceManager.RenderTargetFormats;

    public override string Name => nameof(Renderer);

    public IEnumerable<RenderNode> RenderNodes => _renderers.Values;

    public IReadOnlyDictionary<string, RenderNode> RenderNodeMap => _renderers;

    public uint NumFrameInFlight => GraphicsSettings.MaxFrameInFlight;

    public bool AddNode(RenderNode renderer)
    {
        return AddNode(renderer.Name, renderer);
    }

    public bool AddNode(string name, RenderNode renderer)
    {
        ArgumentNullException.ThrowIfNull(renderer);
        if (_renderers.ContainsKey(renderer.Name))
        {
            _logger.LogWarning(
                "A renderer with the name '{RendererName}' already exists. Skipping addition.",
                renderer.Name
            );
            return false;
        }
        ValidateStencil(renderer.Name, renderer.RequiresStencil);
        _renderers[renderer.Name] = renderer;
        if (!IsInitialized)
        {
            return true;
        }
        if (renderer.Setup(this))
        {
            return true;
        }
        _logger.LogError(
            "Failed to set up renderer '{RendererName}'. Renderer was not added.",
            renderer.Name
        );
        return false;
    }

    /// <summary>
    /// Throws if a node or post effect needs stencil but the depth buffer was created without it.
    /// </summary>
    internal void ValidateStencil(string name, bool requiresStencil)
    {
        if (requiresStencil && !RenderTargetFormats.HasStencil)
        {
            throw new InvalidOperationException(
                $"'{name}' requires a stencil buffer, but the depth buffer format is "
                    + $"{RenderTargetFormats.DepthFormat}. Add it before the engine is built or call "
                    + "EngineBuilder.WithStencilBuffer()."
            );
        }
    }

    public void RemoveNode(RenderNode renderer)
    {
        ArgumentNullException.ThrowIfNull(renderer);
        if (_renderers.TryGetValue(renderer.Name, out var node))
        {
            node.TearDown();
        }
        else
        {
            _logger.LogWarning(
                "No renderers found with the name '{RendererName}'. No action taken.",
                renderer.Name
            );
        }
        _renderers.Remove(renderer.Name);
    }

    public bool TryGetRenderNode(string name, out RenderNode? node)
    {
        return _renderers.TryGetValue(name, out node);
    }

    public void Clear()
    {
        foreach (var kvp in _renderers)
        {
            kvp.Value.TearDown();
        }
        _renderers.Clear();
    }

    /// <summary>
    /// Records a frame and returns the command buffer to submit. If this throws, the command buffer has
    /// been discarded, including one passed in by the caller.
    /// </summary>
    public ICommandBuffer Render(RenderContext context, RenderGraph graph, ICommandBuffer? commandBuffer = null)
    {
        var cmdBuf = commandBuffer ?? context.Context.AcquireCommandBuffer();
        context.IsFrameSkipped = true;
        if (context.WindowSize.Width <= 1 || context.WindowSize.Height <= 1)
        {
            _logger.LogDebug(
                "Window size is too small for rendering (Width: {Width}, Height: {Height}). Skipping render.",
                context.WindowSize.Width,
                context.WindowSize.Height
            );
            return cmdBuf;
        }
        IPointComputeData? pointCompute = null;
        try
        {
            pointCompute = context.Data?.PointComputeData;
            if (pointCompute is not null)
            {
                pointCompute.IsNodeEnabled =
                    _renderers.TryGetValue(nameof(PointComputeNode), out var node)
                    && node is { Enabled: true, IsAttached: true };
            }
            if (!context.BeginFrame())
            {
                context.EndFrame();
                return cmdBuf;
            }
            context.IsFrameSkipped = false;
            foreach (var stage in _renderSequence)
            {
                var stageInfo = RenderStageNames.Names[(int)stage];

                if (stage != RenderStage.SubmitFlag)
                {
                    cmdBuf.PushDebugGroupLabel(stageInfo.Name, stageInfo.Color);
                    graph.Execute(context, cmdBuf, _renderers, stage);
                    cmdBuf.PopDebugGroupLabel();
                }
                else if (cmdBuf.DrawCallCount > 0 || cmdBuf.DispatchCallCount > 0)
                {
                    context.Context.Submit(cmdBuf);
                    cmdBuf = context.Context.AcquireCommandBuffer();
                }
            }
            context.EndFrame();
        }
        catch
        {
            // Nobody else can submit it, and an open command buffer blocks all other threads
            context.Context.Discard(cmdBuf);
            pointCompute?.OnCommandsDiscarded();
            throw;
        }
        return cmdBuf;
    }

    protected override ResultCode OnInitializing()
    {
        foreach (var kvp in _renderers)
        {
            if (!kvp.Value.Setup(this))
            {
                _logger.LogError(
                    "Failed to set up renderer '{RendererName}' during initialization.",
                    kvp.Key
                );
                return ResultCode.RuntimeError;
            }
        }
        return ResultCode.Ok;
    }

    protected override ResultCode OnTearingDown()
    {
        Clear();
        return ResultCode.Ok;
    }
}
