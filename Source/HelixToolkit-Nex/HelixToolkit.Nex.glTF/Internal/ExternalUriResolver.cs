using System.Diagnostics.CodeAnalysis;

namespace HelixToolkit.Nex.glTF.Internal;

/// <summary>
/// Resolves the URIs of external buffers and images. A glTF file is untrusted input, so by default
/// it can only reference files in its own directory and the directories below it.
/// </summary>
internal static class ExternalUriResolver
{
    /// <summary>
    /// Resolves a URI to an absolute file path. The file system is not accessed.
    /// </summary>
    /// <param name="baseDirectory">The directory of the glTF file.</param>
    /// <param name="uri">The percent-encoded URI from the glTF file.</param>
    /// <param name="allowOutside">See <see cref="ImporterConfig.AllowExternalFilesOutsideModelDirectory"/>.</param>
    /// <param name="path">The absolute path on success.</param>
    /// <param name="error">The reason why the URI is rejected.</param>
    /// <returns><see langword="true"/> if the URI may be opened; otherwise <see langword="false"/>.</returns>
    public static bool TryResolve(
        string baseDirectory,
        string uri,
        bool allowOutside,
        [NotNullWhen(true)] out string? path,
        [NotNullWhen(false)] out string? error
    )
    {
        path = null;
        error = null;
        try
        {
            string relative = Uri.UnescapeDataString(uri);
            string root = Path.GetFullPath(baseDirectory.Length == 0 ? "." : baseDirectory);
            string fullPath = Path.GetFullPath(relative, root);
            if (!allowOutside && (Path.IsPathRooted(relative) || !IsBelow(root, fullPath)))
            {
                error =
                    "it is outside the directory of the glTF file. Set "
                    + $"{nameof(ImporterConfig)}.{nameof(ImporterConfig.AllowExternalFilesOutsideModelDirectory)} to load it from a trusted file.";
                return false;
            }
            path = fullPath;
            return true;
        }
        catch (Exception ex)
            when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            error = ex.Message;
            return false;
        }
    }

    private static bool IsBelow(string root, string fullPath)
    {
        string prefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
        return fullPath.StartsWith(
            prefix,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal
        );
    }
}
