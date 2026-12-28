using System.Text.RegularExpressions;

namespace HelixToolkit.Nex.Shaders;

/// <summary>
/// Resolves the text of the built-in GLSL files. They are read from the embedded resources of this
/// assembly, or from a source directory while one is in use (see <see cref="UseDirectory"/>).
/// </summary>
/// <remarks>
/// Files are identified by their resource name relative to this assembly, for example
/// <c>Frag.psBloom.glsl</c> for <c>Frag/psBloom.glsl</c>.
/// </remarks>
public static class ShaderSources
{
    private const string ProjectName = "HelixToolkit.Nex.Shaders";
    private const string HeaderDirectory = "HxHeaders";
    private const int ReadAttempts = 5;
    private const int ReadRetryDelayMs = 20;

    private static readonly Lock _lock = new();
    private static readonly List<DirectoryScope> _scopes = [];
    private static volatile string? _activeDirectory;

    private static readonly Regex _commentRegex = new(
        @"//[^\n]*|/\*.*?\*/",
        RegexOptions.Compiled | RegexOptions.Singleline
    );

    private static readonly Regex _generatedStructRegex = new(
        @"@code_gen\s+struct\s+\w+\s*\{[^}]*\}",
        RegexOptions.Compiled
    );

    private static readonly Regex _whitespaceRegex = new(
        @"\s*([;{}\[\]])\s*|\s+",
        RegexOptions.Compiled
    );

    /// <summary>
    /// Gets the directory the shaders are read from, or <c>null</c> if the embedded ones are used.
    /// </summary>
    public static string? ActiveDirectory => _activeDirectory;

    /// <summary>
    /// Reads the shaders from <paramref name="directory"/> until the returned scope is disposed. Files
    /// that do not exist there are still read from the embedded resources. This affects the whole
    /// process. If several scopes are open, the latest one is used.
    /// </summary>
    /// <param name="directory">The directory that contains <c>Frag</c>, <c>Vert</c>, <c>HxHeaders</c> etc.</param>
    public static IDisposable UseDirectory(string directory)
    {
        ArgumentException.ThrowIfNullOrEmpty(directory);
        var fullPath = Path.GetFullPath(directory);
        if (!Directory.Exists(fullPath))
        {
            throw new DirectoryNotFoundException($"Shader directory '{fullPath}' not found.");
        }
        var scope = new DirectoryScope(fullPath);
        lock (_lock)
        {
            _scopes.Add(scope);
            _activeDirectory = fullPath;
        }
        ShaderCompiler.GlobalCache.Clear();
        return scope;
    }

    /// <summary>
    /// Searches the directory of the application and its parents for the sources of this project, so
    /// that an application started from its build output inside the repository finds them.
    /// </summary>
    /// <param name="startDirectory">Where to start. Defaults to <see cref="AppContext.BaseDirectory"/>.</param>
    /// <returns>The source directory, or <c>null</c> if there is none.</returns>
    public static string? FindSourceDirectory(string? startDirectory = null)
    {
        var current = new DirectoryInfo(startDirectory ?? AppContext.BaseDirectory);
        for (; current is not null; current = current.Parent)
        {
            var candidate = Path.Combine(current.FullName, ProjectName);
            if (Directory.Exists(Path.Combine(candidate, HeaderDirectory)))
            {
                return candidate;
            }
        }
        return null;
    }

    /// <summary>
    /// Gets whether a struct that has a generated C# counterpart (<c>@code_gen</c>) differs between the
    /// active directory and the running application. Such a change needs a rebuild, because the
    /// application still writes the old layout.
    /// </summary>
    /// <param name="name">The name of the file, for example <c>HxHeaders.MeshDraw.glsl</c>.</param>
    public static bool HasGeneratedStructChanges(string name)
    {
        return ReadEmbedded(name) is { } embedded
            && ReadFromDirectory(name) is { } current
            && GetGeneratedStructs(embedded) != GetGeneratedStructs(current);
    }

    /// <summary>
    /// Gets whether a file can be read now. It cannot while another application has locked it. A file
    /// that is missing in the active directory is readable, since the embedded one is used.
    /// </summary>
    /// <param name="name">The name of the file, for example <c>Frag.psBloom.glsl</c>.</param>
    public static bool IsReadable(string name)
    {
        if (GetPath(name) is not { } path || !File.Exists(path))
        {
            return true;
        }
        try
        {
            using var stream = Open(path);
            return true;
        }
        catch (FileNotFoundException)
        {
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Loads a file and records it as a dependency of the shader being built.
    /// </summary>
    internal static string? TryLoad(string name)
    {
        // Also recorded if it is missing, so that creating the file triggers a reload
        ShaderDependencyTracker.Record(name);
        return ReadFromDirectory(name) ?? ReadEmbedded(name);
    }

    /// <summary>
    /// Converts a path below <paramref name="directory"/> to a file name as used by this class.
    /// </summary>
    internal static string? GetName(string directory, string path)
    {
        var parts = Path.GetRelativePath(directory, path)
            .Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        // The project embeds *\*.glsl only
        return parts.Length == 2 && parts[1].EndsWith(".glsl", StringComparison.OrdinalIgnoreCase)
            ? $"{parts[0]}.{parts[1]}"
            : null;
    }

    private static string? ReadEmbedded(string name)
    {
        using var stream = typeof(ShaderSources).Assembly.GetManifestResourceStream(
            $"{ProjectName}.{name}"
        );
        if (stream is null)
        {
            return null;
        }
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static string? GetPath(string name)
    {
        var directory = _activeDirectory;
        var separator = name.IndexOf('.');
        return directory is null || separator <= 0
            ? null
            : Path.Combine(directory, name[..separator], name[(separator + 1)..]);
    }

    private static FileStream Open(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    private static string? ReadFromDirectory(string name)
    {
        if (GetPath(name) is not { } path)
        {
            return null;
        }
        for (var attempt = 1; ; ++attempt)
        {
            if (!File.Exists(path))
            {
                return null;
            }
            try
            {
                using var stream = Open(path);
                using var reader = new StreamReader(stream);
                return reader.ReadToEnd();
            }
            catch (Exception ex)
                when (ex is IOException or UnauthorizedAccessException && attempt < ReadAttempts)
            {
                Thread.Sleep(ReadRetryDelayMs); // The editor is still writing it
            }
        }
    }

    private static string GetGeneratedStructs(string source)
    {
        var matches = _generatedStructRegex.Matches(_commentRegex.Replace(source, string.Empty));
        return string.Join('\n', matches.Select(m =>
                _whitespaceRegex.Replace(m.Value, w => w.Groups[1].Success ? w.Groups[1].Value : " ")
            ));
    }

    private sealed class DirectoryScope(string directory) : IDisposable
    {
        public void Dispose()
        {
            lock (_lock)
            {
                if (!_scopes.Remove(this))
                {
                    return;
                }
                _activeDirectory = _scopes.Count > 0 ? _scopes[^1].Directory : null;
            }
            ShaderCompiler.GlobalCache.Clear();
        }

        public string Directory { get; } = directory;
    }
}
