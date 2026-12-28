using System.Text;

namespace ShaderEditor;

/// <summary>
/// A GLSL file that is open in the editor. The text uses <c>\n</c> as line ending. Encoding and line
/// endings of the file are kept when it is saved.
/// </summary>
internal sealed class ShaderDocument
{
    private Encoding _encoding = Encoding.UTF8;
    private string _newLine = "\n";
    private string _originalText;
    private string _savedText;

    /// <summary>Gets the path of the file.</summary>
    public string Path { get; }

    /// <summary>Gets the name used by the engine, for example <c>Frag.psToneGamma.glsl</c>.</summary>
    public string Name { get; }

    public string Text { get; private set; }

    /// <summary>Gets the number of lines.</summary>
    public int LineCount { get; private set; }

    /// <summary>Gets the number of characters in the longest line.</summary>
    public int MaxLineLength { get; private set; }

    /// <summary>
    /// Changes if the text was replaced by something other than the text box, which then has to drop its
    /// own copy of the text.
    /// </summary>
    public int Version { get; private set; }

    /// <summary>Gets when the text was last edited.</summary>
    public long LastEditMs { get; private set; }

    public bool IsDirty => Text != _savedText;

    /// <summary>
    /// Gets whether another application changed the file while there are unsaved edits. The user has to
    /// decide between <see cref="Overwrite"/> and <see cref="LoadFile"/>.
    /// </summary>
    public bool HasConflict { get; private set; }

    /// <summary>Gets whether the text differs from the one that was opened.</summary>
    public bool IsModified => Text != _originalText;

    public ShaderDocument(string path)
    {
        Path = path;
        var folder = System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(path));
        Name = $"{folder}.{System.IO.Path.GetFileName(path)}";

        _originalText = _savedText = Text = ReadFile();
        Measure();
    }

    /// <summary>Takes over the text of the text box.</summary>
    public void Edit(string text)
    {
        Text = Normalize(text);
        LastEditMs = Environment.TickCount64;
        Measure();
    }

    /// <summary>
    /// Saves the text, unless another application changed the file. See <see cref="HasConflict"/>.
    /// </summary>
    /// <returns>Whether the text was saved.</returns>
    public bool Save()
    {
        HasConflict = IsChangedByOthers();
        if (!HasConflict)
        {
            Overwrite();
        }
        return !HasConflict;
    }

    /// <summary>Saves the text, and drops the changes of other applications.</summary>
    public void Overwrite()
    {
        File.WriteAllText(Path, Text.Replace("\n", _newLine), _encoding);
        _savedText = Text;
        HasConflict = false;
    }

    /// <summary>
    /// Restores the text that was opened and saves it, unless another application changed the file.
    /// </summary>
    /// <returns>Whether the text was restored.</returns>
    public bool Revert()
    {
        HasConflict = IsChangedByOthers();
        if (!HasConflict)
        {
            Replace(_originalText);
            Overwrite();
        }
        return !HasConflict;
    }

    /// <summary>
    /// Loads the file again if another application changed it. If there are unsaved edits, they are kept
    /// and <see cref="HasConflict"/> is set.
    /// </summary>
    public void SyncWithFile()
    {
        if (!IsChangedByOthers())
        {
            HasConflict = false;
        }
        else if (IsDirty)
        {
            HasConflict = true;
        }
        else
        {
            LoadFile();
        }
    }

    /// <summary>
    /// Loads the file, and drops unsaved edits. <see cref="Revert"/> returns to this version from now on,
    /// so that it does not undo the changes of the other application.
    /// </summary>
    public void LoadFile()
    {
        var text = ReadFile();
        _originalText = _savedText = text;
        HasConflict = false;
        if (text != Text)
        {
            Replace(text);
        }
    }

    /// <summary>
    /// Finds the only line with the given code, ignoring white space.
    /// </summary>
    /// <returns>The one-based line number, or <c>null</c> if there is no such line or several.</returns>
    public int? FindLine(string code)
    {
        var expected = RemoveWhiteSpace(code);
        if (expected.Length == 0)
        {
            return null;
        }
        int? found = null;
        var lines = Text.Split('\n');
        for (var i = 0; i < lines.Length; ++i)
        {
            var comment = lines[i].IndexOf("//", StringComparison.Ordinal);
            var line = comment >= 0 ? lines[i][..comment] : lines[i];
            if (RemoveWhiteSpace(line) != expected)
            {
                continue;
            }
            if (found is not null)
            {
                return null;
            }
            found = i + 1;
        }
        return found;
    }

    private void Replace(string text)
    {
        Text = text;
        ++Version;
        Measure();
    }

    private void Measure()
    {
        LineCount = 0;
        MaxLineLength = 0;
        foreach (var line in Text.AsSpan().EnumerateLines())
        {
            ++LineCount;
            MaxLineLength = Math.Max(MaxLineLength, line.Length + (3 * line.Count('\t')));
        }
    }

    private bool IsChangedByOthers()
    {
        if (!File.Exists(Path))
        {
            return false;
        }
        var text = ReadFile();
        return text != _savedText && text != Text;
    }

    /// <summary>
    /// Reads the file, and remembers its encoding and line endings, which another application may have
    /// changed since the last time.
    /// </summary>
    private string ReadFile()
    {
        var bytes = File.ReadAllBytes(Path);
        _encoding = GetEncoding(bytes);
        var preamble = _encoding.Preamble.Length;
        var text = _encoding.GetString(bytes, preamble, bytes.Length - preamble);
        _newLine = text.Contains("\r\n") ? "\r\n" : "\n";
        return Normalize(text);
    }

    private static Encoding GetEncoding(byte[] bytes)
    {
        if (bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble))
        {
            return Encoding.UTF8;
        }
        // One of the third party files is not valid UTF-8
        return System.Text.Unicode.Utf8.IsValid(bytes)
            ? new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)
            : Encoding.Latin1;
    }

    private static string Normalize(string text) => text.Replace("\r\n", "\n");

    private static string RemoveWhiteSpace(string text) =>
        string.Concat(text.Where(c => !char.IsWhiteSpace(c)));
}
