namespace HelixToolkit.Nex.Rendering;

public readonly record struct RenderResources(
    RenderContext RenderContext,
    ICommandBuffer CmdBuffer,
    RenderPass Pass,
    Framebuffer Framebuf,
    Dependencies Deps,
    Dictionary<string, TextureHandle> Textures,
    Dictionary<string, BufferHandle> Buffers
);

public abstract class RenderNode : IDisposable, IShaderReloadable
{
    private static readonly ILogger _logger = LogManager.Create<RenderNode>();
    protected Renderer? Renderer { private set; get; }

    public abstract string Name { get; }
    public abstract Color4 DebugColor { get; }
    public virtual string Description { get; } = "";

    /// <summary>
    /// Gets or sets a value indicating whether this render node is enabled.
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Gets a value indicating whether this node uses the stencil aspect of the scene depth buffer. The
    /// engine only creates one if a node or post effect asks for it when the engine is built.
    /// <para>
    /// The stencil buffer is cleared to 0 at the start of each frame and shared by all nodes. A node must
    /// set the bits it wrote back to 0, or the next node must clear them with <see cref="RenderPass.Stencil"/>.
    /// </para>
    /// </summary>
    public virtual bool RequiresStencil => false;

    public IContext? Context => Renderer?.Context;

    public IResourceManager? ResourceManager => Renderer?.ResourceManager;

    private bool _isAttached = false;

    private readonly ShaderDependencyTracker _shaderDependencies = new();

    private ITracer? _tracer;

    /// <summary>
    /// Byte array representation of the node name for use in debug labels. This is populated during setup to avoid repeated string encoding during rendering.
    /// </summary>
    protected byte[] NameBytes { private set; get; } = [];

    /// <summary>
    /// Gets a value indicating whether the render node is currently attached to a renderer.
    /// </summary>
    public bool IsAttached => Renderer != null && _isAttached;

    internal bool Setup(Renderer renderer)
    {
        if (IsAttached)
        {
            if (Renderer == renderer)
            {
                return IsAttached;
            }
            throw new InvalidOperationException(
                "RenderNode is already attached to another Renderer."
            );
        }
        _logger.LogInformation("Setting up RenderNode: {Name}", Name);
        _tracer = TracerFactory.GetTracer($"{nameof(RenderNode)}[{Name}]");
        using var scope = _tracer.BeginScope($"Attaching renderer: {Name}");
        NameBytes = System.Text.Encoding.UTF8.GetBytes(Name);
        Renderer = renderer;
        _isAttached = _shaderDependencies.Track(OnSetup);
        _logger.LogInformation("RenderNode {Name} setup complete. Attached: {IsAttached}", Name, IsAttached);
        return IsAttached;
    }

    protected abstract bool OnSetup();

    /// <inheritdoc />
    public virtual ShaderReloadResult ReloadShaders(IReadOnlySet<string> changedFiles)
    {
        return IsAttached
            ? _shaderDependencies.Reload(Name, changedFiles, OnReloadShaders)
            : ShaderReloadResult.Unaffected;
    }

    /// <summary>
    /// Called when a shader file loaded by <see cref="OnSetup"/> has changed. Override it to create
    /// the pipelines again and replace the current ones, for example with
    /// <see cref="Disposer.Replace{T}"/>. If a shader does not compile, keep the current pipelines and
    /// return <c>false</c> or throw.
    /// </summary>
    /// <returns><c>true</c> if the new pipelines are in use.</returns>
    protected virtual bool OnReloadShaders()
    {
        _logger.LogWarning("RenderNode {Name} does not support reloading its shaders.", Name);
        return false;
    }

    internal void TearDown()
    {
        if (!IsAttached)
        {
            return;
        }
        _logger.LogInformation("Tearing down RenderNode: {Name}", Name);
        // Mark as detached before calling into teardown logic to prevent re-entrant calls.
        _isAttached = false;
        using var scope = _tracer?.BeginScope($"Detaching renderer: {Name}");
        OnTeardown();
        Renderer?.RemoveNode(this);
        Renderer = null;
        _logger.LogInformation("RenderNode {Name} teardown complete.", Name);
    }

    protected virtual void OnTeardown() { }

    protected abstract bool CanRender(in RenderResources res);

    public void Render(in RenderResources res)
    {
        if (!IsAttached)
        {
            return;
        }
        if (!CanRender(in res))
        {
            return;
        }
        using var scope = _tracer?.BeginScope(nameof(Render));
        res.CmdBuffer.PushDebugGroupLabel(NameBytes, DebugColor);
        res.Deps.Clear();
        OnSetupRender(res);
        if (BeginRender(in res))
        {
            OnRender(in res);
            EndRender(in res);
        }
        res.CmdBuffer.PopDebugGroupLabel();
    }

    /// <summary>
    /// Setup all the resource dependencies for this render node. This is called before the render pass begins, and can be used to bind resources or set up any necessary state.
    /// </summary>
    /// <param name="res">The render resources for the current frame.</param>
    protected abstract void OnSetupRender(in RenderResources res);

    protected virtual bool BeginRender(in RenderResources res)
    {
        res.CmdBuffer.BeginRendering(res.Pass, res.Framebuf, res.Deps);
        return true;
    }

    protected abstract void OnRender(in RenderResources res);

    protected virtual void EndRender(in RenderResources res)
    {
        res.CmdBuffer.EndRendering();
    }

    public abstract void AddToGraph(RenderGraph graph);

    public override string ToString()
    {
        return Name;
    }

    #region IDisposable Support
    private bool _disposedValue;

    public bool IsDisposed => _disposedValue;

    protected virtual void Dispose(bool disposing)
    {
        if (!_disposedValue)
        {
            if (disposing)
            {
                TearDown();
            }

            // TODO: free unmanaged resources (unmanaged objects) and override finalizer
            // TODO: set large fields to null
            _disposedValue = true;
        }
    }

    // // TODO: override finalizer only if 'Dispose(bool disposing)' has code to free unmanaged resources
    // ~RenderNode()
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
    #endregion
}

public abstract class ComputeNode : RenderNode
{
    protected override bool BeginRender(in RenderResources res)
    {
        // Compute nodes do not begin a render pass.
        res.CmdBuffer.PushDebugGroupLabel(NameBytes, DebugColor);
        return true;
    }

    protected override void EndRender(in RenderResources res)
    {
        res.CmdBuffer.PopDebugGroupLabel();
        // Compute nodes do not end a render pass.
    }
}
