namespace HelixToolkit.Nex.Material;

/// <summary>
/// Creates and caches the compute pipelines of <see cref="PointComputeShader"/>s.
/// </summary>
public interface IPointComputeManager : IDisposable
{
    /// <summary>
    /// Gets the number of shaders in the cache, including those that do not compile.
    /// </summary>
    int Count { get; }

    /// <summary>
    /// Gets the pipeline of a shader. It is compiled by the first call.
    /// </summary>
    /// <returns><see cref="ComputePipelineHandle.Null"/> if the shader does not compile.</returns>
    ComputePipelineHandle GetPipeline(PointComputeShader shader);

    /// <summary>
    /// Destroys the pipeline of a shader that is no longer used.
    /// </summary>
    /// <returns><c>false</c> if the shader is not in the cache.</returns>
    bool Remove(PointComputeShader shader);

    /// <summary>
    /// Destroys all pipelines.
    /// </summary>
    void Clear();
}

/// <inheritdoc cref="IPointComputeManager"/>
public sealed class PointComputeManager(IContext context) : IPointComputeManager, IShaderReloadable
{
    private static readonly ILogger _logger = LogManager.Create<PointComputeManager>();

    private readonly IContext _context = context;
    private readonly Dictionary<PointComputeShader, ComputePipelineResource> _pipelines = [];
    private readonly ShaderDependencyTracker _shaderDependencies = new();
    private readonly object _lock = new();
    private bool _disposed;

    /// <inheritdoc/>
    public int Count
    {
        get
        {
            lock (_lock)
            {
                return _pipelines.Count;
            }
        }
    }

    /// <inheritdoc/>
    public ComputePipelineHandle GetPipeline(PointComputeShader shader)
    {
        ArgumentNullException.ThrowIfNull(shader);
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _pipelines.TryGetValue(shader, out var pipeline) ? pipeline : AddPipeline(shader);
        }
    }

    // Separate, since the closure would be allocated by every call of GetPipeline
    private ComputePipelineResource AddPipeline(PointComputeShader shader)
    {
        var pipeline = _shaderDependencies.Track(() => CreatePipeline(shader));
        _pipelines.Add(shader, pipeline); // Also if it failed, to report the error only once
        return pipeline;
    }

    /// <inheritdoc/>
    public ShaderReloadResult ReloadShaders(IReadOnlySet<string> changedFiles)
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _shaderDependencies.Reload(nameof(PointComputeManager), changedFiles, RecreatePipelines);
        }
    }

    private bool RecreatePipelines()
    {
        var succeeded = true;
        foreach (var (shader, previous) in _pipelines.ToArray())
        {
            var pipeline = CreatePipeline(shader);
            if (pipeline.Valid)
            {
                _pipelines[shader] = pipeline;
                previous.Dispose();
            }
            else if (previous.Valid) // Otherwise the custom code is wrong, not the changed file
            {
                succeeded = false;
            }
        }
        return succeeded;
    }

    private ComputePipelineResource CreatePipeline(PointComputeShader shader)
    {
        try
        {
            // A mistake in custom code must not stop the application in debug builds
            using var asserts = HxDebug.TemporarilyDisableAsserts();
            using var module = _context.CreateShaderModuleGlsl(
                GpuPointCompute.GenerateComputeShader(shader.Code, shader.AdditionalCode),
                ShaderStage.Compute,
                $"PointCompute_{shader.Name}"
            );
            if (module.Valid)
            {
                var pipeline = _context.CreateComputePipeline(
                    new ComputePipelineDesc { ComputeShader = module }
                );
                if (pipeline.Valid)
                {
                    return pipeline;
                }
            }
            _logger.LogError("Failed to compile point compute shader '{NAME}'.", shader.Name);
        }
        catch (InvalidOperationException ex) // The shader cannot be built
        {
            _logger.LogError(ex, "Failed to compile point compute shader '{NAME}'.", shader.Name);
        }
        return ComputePipelineResource.Null;
    }

    /// <inheritdoc/>
    public bool Remove(PointComputeShader shader)
    {
        lock (_lock)
        {
            if (!_pipelines.Remove(shader, out var pipeline))
            {
                return false;
            }
            pipeline.Dispose();
            return true;
        }
    }

    /// <inheritdoc/>
    public void Clear()
    {
        lock (_lock)
        {
            foreach (var pipeline in _pipelines.Values)
            {
                pipeline.Dispose();
            }
            _pipelines.Clear();
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            Clear();
            _disposed = true;
        }
    }
}
