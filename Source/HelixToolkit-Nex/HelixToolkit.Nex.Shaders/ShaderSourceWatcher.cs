using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Logging;

namespace HelixToolkit.Nex.Shaders;

/// <summary>
/// Collects the GLSL files that change in a source directory. The changes are polled, so the owner
/// decides on which thread and when they are handled.
/// </summary>
public sealed class ShaderSourceWatcher : IDisposable
{
    // An editor raises several events per save, and may replace the file instead of writing to it
    private const long SettleTimeMs = 100;

    private static readonly ILogger _logger = LogManager.Create<ShaderSourceWatcher>();

    private readonly Lock _lock = new();
    private readonly FileSystemWatcher _watcher;
    private HashSet<string> _changed = CreateSet();
    private long _lastChangeMs;
    private volatile bool _hasChanges;

    /// <summary>
    /// Gets the watched directory.
    /// </summary>
    public string Directory { get; }

    public ShaderSourceWatcher(string directory)
    {
        Directory = Path.GetFullPath(directory);
        _watcher = new FileSystemWatcher(Directory, "*.glsl")
        {
            IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
        };
        _watcher.Changed += (_, e) => Add(e.FullPath);
        _watcher.Created += (_, e) => Add(e.FullPath);
        _watcher.Deleted += (_, e) => Add(e.FullPath);
        _watcher.Renamed += (_, e) =>
        {
            Add(e.OldFullPath);
            Add(e.FullPath);
        };
        _watcher.Error += (_, e) =>
        {
            _logger.LogWarning(e.GetException(), "Lost shader file events. Reloading all shaders.");
            AddAllFiles();
        };
        _watcher.EnableRaisingEvents = true;
    }

    /// <summary>
    /// Takes the files that changed since the last call, once no further change arrives for a moment.
    /// </summary>
    public bool TryTakeChanges([NotNullWhen(true)] out IReadOnlySet<string>? changedFiles)
    {
        changedFiles = null;
        if (!_hasChanges)
        {
            return false;
        }
        lock (_lock)
        {
            if (Environment.TickCount64 - _lastChangeMs < SettleTimeMs)
            {
                return false;
            }
            changedFiles = _changed;
            _changed = CreateSet();
            _hasChanges = false;
            return true;
        }
    }

    /// <summary>
    /// Reports files again that could not be handled yet, for example because they are locked.
    /// </summary>
    /// <param name="files">File names returned by <see cref="TryTakeChanges"/>.</param>
    public void Retry(IEnumerable<string> files)
    {
        lock (_lock)
        {
            _changed.UnionWith(files);
            _lastChangeMs = Environment.TickCount64;
            _hasChanges = _changed.Count > 0;
        }
    }

    public void Dispose() => _watcher.Dispose();

    // Runs on a thread of the watcher, where an exception would end the process
    private void AddAllFiles()
    {
        try
        {
            foreach (
                var path in System.IO.Directory.EnumerateFiles(
                    Directory,
                    "*.glsl",
                    SearchOption.AllDirectories
                )
            )
            {
                Add(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogError(
                ex,
                "Cannot read '{DIRECTORY}'. Restart the application to watch its shaders again.",
                Directory
            );
        }
    }

    private static HashSet<string> CreateSet() => new(StringComparer.OrdinalIgnoreCase);

    private void Add(string path)
    {
        if (ShaderSources.GetName(Directory, path) is not { } name)
        {
            return;
        }
        lock (_lock)
        {
            _changed.Add(name);
            _lastChangeMs = Environment.TickCount64;
            _hasChanges = true;
        }
    }
}
