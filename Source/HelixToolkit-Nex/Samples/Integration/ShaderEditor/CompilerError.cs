using System.Text.RegularExpressions;

namespace ShaderEditor;

/// <summary>
/// An error reported while shaders were reloaded.
/// </summary>
/// <param name="Message">The message.</param>
/// <param name="Document">The file with the error, if it could be determined.</param>
/// <param name="Line">The one-based line number in <paramref name="Document"/>.</param>
internal sealed partial record CompilerError(string Message, ShaderDocument? Document, int? Line)
{
    /// <summary>
    /// Extracts the errors from the log.
    /// </summary>
    /// <remarks>
    /// The compiler sees one source with all includes, so its line numbers do not match the files. It
    /// also logs this source, which is used to look up the code of the line in the changed files.
    /// </remarks>
    public static List<CompilerError> Parse(
        IReadOnlyList<string> log,
        IReadOnlyList<ShaderDocument> changedDocuments
    )
    {
        var errors = new List<CompilerError>();
        for (var i = 0; i < log.Count; ++i)
        {
            foreach (Match match in ErrorRegex().Matches(log[i]))
            {
                if (match.Groups["message"].Value.StartsWith("compilation terminated"))
                {
                    continue;
                }
                // The source follows the message, before the messages of the next shader
                var source = log.Skip(i + 1)
                    .TakeWhile(m => !ErrorRegex().IsMatch(m))
                    .FirstOrDefault(m => m.TrimStart().StartsWith("1: ", StringComparison.Ordinal));
                errors.Add(Locate(match, source, changedDocuments));
            }
        }
        // The same file is usually compiled for several pipelines
        return errors.Count > 0
            ? [.. errors.Distinct()]
            :
            [
                .. log.Select(m => m.Trim())
                    .Where(m => m.Length > 0)
                    .Distinct()
                    .Select(m => new CompilerError(m, null, null)),
            ];
    }

    private static CompilerError Locate(
        Match match,
        string? source,
        IReadOnlyList<ShaderDocument> changedDocuments
    )
    {
        var message = match.Groups["message"].Value.Trim();
        var prefix = $"{match.Groups["line"].Value}: ";
        var code = source
            ?.Split('\n')
            .FirstOrDefault(l => l.StartsWith(prefix, StringComparison.Ordinal))
            ?[prefix.Length..]
            .Trim();
        if (string.IsNullOrEmpty(code))
        {
            return new CompilerError(message, null, null);
        }
        foreach (var document in changedDocuments)
        {
            if (document.FindLine(code) is { } line)
            {
                return new CompilerError(message, document, line);
            }
        }
        return new CompilerError($"{message}\n    {code}", null, null);
    }

    [GeneratedRegex(@"^ERROR: [^:\r\n]*:(?<line>\d+): (?:'' :\s*)?(?<message>.+)$", RegexOptions.Multiline)]
    private static partial Regex ErrorRegex();
}
