namespace HelixToolkit.Nex.Engine;

/// <summary>
/// The outcome of a shader reload.
/// </summary>
/// <param name="ChangedFiles">The changed files, for example <c>Frag.psBloom.glsl</c>.</param>
/// <param name="Reloaded">The names of the render nodes and material managers that were updated.</param>
/// <param name="Failed">
/// The names of the render nodes and material managers that still use the previous shaders. The compiler
/// errors are in the log.
/// </param>
/// <param name="LayoutChanges">
/// The changed files with a modified <c>@code_gen</c> struct. The application must be rebuilt, since it
/// still writes the old layout.
/// </param>
public sealed record ShaderReloadReport(
    IReadOnlyList<string> ChangedFiles,
    IReadOnlyList<string> Reloaded,
    IReadOnlyList<string> Failed,
    IReadOnlyList<string> LayoutChanges
)
{
    /// <summary>
    /// Gets whether all affected pipelines use the changed shaders.
    /// </summary>
    public bool Succeeded => Failed.Count == 0;
}

/// <summary>
/// Watches the GLSL files of the built-in shaders and rebuilds the affected pipelines of an engine at
/// the start of the next frame. Created by <see cref="Engine.EnableShaderHotReload"/>.
/// </summary>
public sealed class ShaderHotReload : IDisposable
{
    private static readonly ILogger _logger = LogManager.Create<ShaderHotReload>();

    private readonly Engine _engine;
    private readonly ShaderSourceWatcher _watcher;
    private readonly IDisposable _sourceScope;
    private readonly HashSet<string> _locked = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Gets the directory that is watched.
    /// </summary>
    public string SourceDirectory => _watcher.Directory;

    /// <summary>
    /// Gets the outcome of the latest reload, or <c>null</c> if there was none.
    /// </summary>
    public ShaderReloadReport? LastReport { get; private set; }

    /// <summary>
    /// Raised on the render thread after each reload, for example to show the errors in the UI.
    /// </summary>
    public event Action<ShaderReloadReport>? Reloaded;

    internal ShaderHotReload(Engine engine, string sourceDirectory)
    {
        _engine = engine;
        _watcher = new ShaderSourceWatcher(sourceDirectory);
        _sourceScope = ShaderSources.UseDirectory(sourceDirectory);
        _logger.LogInformation("Watching shaders in '{DIRECTORY}'.", SourceDirectory);
    }

    /// <summary>
    /// Applies the changes since the last frame, if any.
    /// </summary>
    internal void Update()
    {
        if (!_watcher.TryTakeChanges(out var changedFiles))
        {
            return;
        }
        var readable = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in changedFiles)
        {
            if (ShaderSources.IsReadable(file))
            {
                readable.Add(file);
                _locked.Remove(file);
            }
            else
            {
                RetryLater(file);
            }
        }
        if (readable.Count > 0)
        {
            Reload(readable);
        }
    }

    /// <summary>
    /// Rebuilds all pipelines that use one of the given files. Call it on the render thread while no
    /// command buffer is being recorded.
    /// </summary>
    /// <param name="changedFiles">The file names, for example <c>Frag.psBloom.glsl</c>.</param>
    public ShaderReloadReport Reload(IReadOnlySet<string> changedFiles)
    {
        var start = Stopwatch.GetTimestamp();
        // Its keys do not cover the included files
        ShaderCompiler.GlobalCache.Clear();

        var layoutChanges = changedFiles.Where(HasLayoutChanges).ToArray();
        if (layoutChanges.Length > 0)
        {
            _logger.LogWarning(
                "A @code_gen struct has changed in {FILES}. Rebuild the application, since it still uses the old layout.",
                string.Join(", ", layoutChanges)
            );
        }

        var reloaded = new List<string>();
        var failed = new List<string>();
        var resources = _engine.ResourceManager;
        Reload(resources.PBRMaterialManager, nameof(resources.PBRMaterialManager));
        Reload(resources.PointMaterialManager, nameof(resources.PointMaterialManager));
        Reload(resources.PointComputeManager, nameof(resources.PointComputeManager));
        Reload(resources.BillboardMaterialManager, nameof(resources.BillboardMaterialManager));
        Reload(resources.LineMaterialManager, nameof(resources.LineMaterialManager));
        foreach (var node in _engine.Renderer.RenderNodes)
        {
            Reload(node, node.Name);
        }

        var report = new ShaderReloadReport([.. changedFiles], reloaded, failed, layoutChanges);
        LastReport = report;
        if (report.Succeeded)
        {
            _logger.LogInformation(
                "Reloaded {FILES} in {MS:F0} ms. Updated: {UPDATED}",
                string.Join(", ", changedFiles),
                Stopwatch.GetElapsedTime(start).TotalMilliseconds,
                string.Join(", ", reloaded)
            );
        }
        else
        {
            _logger.LogError(
                "Failed to reload {FILES}. Still using the previous shaders: {FAILED}",
                string.Join(", ", changedFiles),
                string.Join(", ", failed)
            );
        }
        NotifyReloaded(report);
        return report;

        void Reload(object? target, string name)
        {
            // A custom material manager may not support it
            switch ((target as IShaderReloadable)?.ReloadShaders(changedFiles))
            {
                case ShaderReloadResult.Reloaded:
                    reloaded.Add(name);
                    break;
                case ShaderReloadResult.Failed:
                    failed.Add(name);
                    break;
            }
        }
    }

    private bool HasLayoutChanges(string file)
    {
        try
        {
            return ShaderSources.HasGeneratedStructChanges(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            RetryLater(file);
            return false;
        }
    }

    private void RetryLater(string file)
    {
        if (_locked.Add(file))
        {
            _logger.LogWarning(
                "Cannot read {FILE}, because another application uses it. Trying again until it is available.",
                file
            );
        }
        _watcher.Retry([file]);
    }

    // The render loop must not stop because the UI fails to show a report
    private void NotifyReloaded(ShaderReloadReport report)
    {
        foreach (var handler in Reloaded?.GetInvocationList() ?? [])
        {
            try
            {
                ((Action<ShaderReloadReport>)handler)(report);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "A handler of {EVENT} failed.", nameof(Reloaded));
            }
        }
    }

    public void Dispose()
    {
        _watcher.Dispose();
        _sourceScope.Dispose();
    }
}
