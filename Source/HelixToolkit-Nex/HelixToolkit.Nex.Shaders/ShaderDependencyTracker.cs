using Microsoft.Extensions.Logging;

namespace HelixToolkit.Nex.Shaders;

/// <summary>
/// The outcome of <see cref="IShaderReloadable.ReloadShaders"/>.
/// </summary>
public enum ShaderReloadResult
{
    /// <summary>None of the changed files is used.</summary>
    Unaffected,

    /// <summary>The pipelines were rebuilt.</summary>
    Reloaded,

    /// <summary>The changed shaders could not be built. The previous pipelines are still in use.</summary>
    Failed,
}

/// <summary>
/// An owner of pipelines that can rebuild them while the application runs.
/// </summary>
public interface IShaderReloadable
{
    /// <summary>
    /// Rebuilds the pipelines that use one of the changed files. Call it on the render thread while no
    /// command buffer is being recorded.
    /// </summary>
    /// <param name="changedFiles">The names of the files as used by <see cref="ShaderSources"/>.</param>
    ShaderReloadResult ReloadShaders(IReadOnlySet<string> changedFiles);
}

/// <summary>
/// Remembers which GLSL files, including nested includes, the pipelines of one owner were built from.
/// </summary>
public sealed class ShaderDependencyTracker
{
    private static readonly ILogger _logger = LogManager.Create<ShaderDependencyTracker>();

    [ThreadStatic]
    private static HashSet<string>? _recording;

    private readonly HashSet<string> _files = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Gets the names of the files.
    /// </summary>
    public IReadOnlySet<string> Files => _files;

    /// <summary>
    /// Runs <paramref name="build"/> and adds the files that it loads.
    /// </summary>
    public T Track<T>(Func<T> build)
    {
        using var scope = new RecordingScope(_files);
        return build();
    }

    /// <summary>
    /// Runs <paramref name="rebuild"/> if one of the changed files is used. Exceptions are logged and
    /// reported as <see cref="ShaderReloadResult.Failed"/>.
    /// </summary>
    /// <param name="owner">The name to use in log messages.</param>
    /// <param name="changedFiles">The changed files.</param>
    /// <param name="rebuild">
    /// Rebuilds the pipelines. It must keep the previous ones and return <c>false</c> or throw if a
    /// shader does not compile.
    /// </param>
    public ShaderReloadResult Reload(
        string owner,
        IReadOnlySet<string> changedFiles,
        Func<bool> rebuild
    )
    {
        if (!_files.Overlaps(changedFiles))
        {
            return ShaderReloadResult.Unaffected;
        }

        var files = new HashSet<string>(_files.Comparer);
        var succeeded = false;
        try
        {
            // A typo in a shader must not stop the application in debug builds
            using var asserts = HxDebug.TemporarilyDisableAsserts();
            using var scope = new RecordingScope(files);
            succeeded = rebuild();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to reload the shaders of '{OWNER}'.", owner);
        }

        if (succeeded)
        {
            _files.Clear();
        }
        // After a failure, the build may have stopped before it loaded all files. Keep the old ones too.
        _files.UnionWith(files);
        return succeeded ? ShaderReloadResult.Reloaded : ShaderReloadResult.Failed;
    }

    internal static void Record(string file) => _recording?.Add(file);

    internal static void Record(IEnumerable<string> files) => _recording?.UnionWith(files);

    /// <summary>
    /// Adds the files loaded by the current thread to a set, and to the set of the enclosing scope.
    /// </summary>
    internal readonly struct RecordingScope : IDisposable
    {
        private readonly HashSet<string> _files;
        private readonly HashSet<string>? _outer;

        public RecordingScope(HashSet<string> files)
        {
            _files = files;
            _outer = _recording;
            _recording = files;
        }

        public void Dispose()
        {
            _recording = _outer;
            _outer?.UnionWith(_files);
        }
    }
}
