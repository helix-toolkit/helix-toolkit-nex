using System.Diagnostics.CodeAnalysis;

namespace HelixToolkit.Nex.glTF.Internal;

/// <summary>
/// Decodes <c>data:</c> URIs, which embed a buffer or an image in the glTF file.
/// </summary>
internal static class DataUri
{
    private const string Prefix = "data:";
    private const string Base64Marker = ";base64,";

    public static bool IsDataUri([NotNullWhen(true)] string? uri) =>
        uri is not null && uri.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Decodes a URI like <c>data:image/png;base64,...</c>.
    /// </summary>
    /// <param name="uri">The data URI.</param>
    /// <param name="data">The decoded data on success.</param>
    /// <param name="error">What is wrong with the URI, to be appended to the name of the element.</param>
    public static bool TryDecode(
        string uri,
        [NotNullWhen(true)] out byte[]? data,
        [NotNullWhen(false)] out string? error
    )
    {
        data = null;
        error = null;
        int marker = uri.IndexOf(Base64Marker, StringComparison.OrdinalIgnoreCase);
        if (marker < 0)
        {
            error = "has invalid data URI format (missing base64 marker)";
            return false;
        }

        var base64 = uri.AsSpan(marker + Base64Marker.Length);
        if (base64.Contains('%'))
        {
            base64 = Uri.UnescapeDataString(base64.ToString());
        }
        base64 = base64.TrimEnd();
        int padding = base64.EndsWith("==") ? 2 : base64.EndsWith("=") ? 1 : 0;
        // Too large only when there is white space between the characters
        var buffer = new byte[(int)(base64.Length * 3L / 4) - Math.Min(padding, base64.Length / 2)];
        if (!Convert.TryFromBase64Chars(base64, buffer, out int size))
        {
            error = "contains invalid base64 data";
            return false;
        }
        data = size == buffer.Length ? buffer : buffer[..size];
        return true;
    }
}
