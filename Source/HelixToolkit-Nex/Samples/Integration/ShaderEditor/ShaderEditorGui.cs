using System.Numerics;
using HelixToolkit.Nex.Engine;
using ImGuiNET;
using Gui = ImGuiNET.ImGui;
using TextureHandle = HelixToolkit.Nex.Handle<HelixToolkit.Nex.Graphics.Texture>;

namespace ShaderEditor;

/// <summary>
/// The file list, the text editor and the messages.
/// </summary>
internal sealed partial class ShaderEditorDemo
{
    private const string FirstFile = "Frag.psToneGamma.glsl";
    private const float FileListWidth = 200f;
    private const float MessagesHeight = 150f;
    private const long AutoSaveDelayMs = 400;
    private const uint MinTextCapacity = 64 * 1024;

    private const ImGuiWindowFlags PanelFlags =
        ImGuiWindowFlags.NoResize
        | ImGuiWindowFlags.NoMove
        | ImGuiWindowFlags.NoCollapse
        | ImGuiWindowFlags.NoBringToFrontOnFocus;

    private static readonly Vector4 _errorColor = new(1f, 0.45f, 0.4f, 1f);
    private static readonly Vector4 _warningColor = new(1f, 0.8f, 0.3f, 1f);
    private static readonly Vector4 _successColor = new(0.5f, 0.9f, 0.5f, 1f);

    private readonly List<(string Folder, string[] Files)> _folders = [];
    private readonly Dictionary<string, ShaderDocument> _documents = [];
    private List<CompilerError> _errors = [];
    private string _status = string.Empty;
    private Vector4 _statusColor = _successColor;
    private string _filter = string.Empty;
    private ShaderDocument? _document;
    private bool _autoSave;

    // Changed files that could not be read yet
    private readonly HashSet<ShaderDocument> _outdated = [];

    private bool _closeRequested;

    private int? _goToLine;

    // Set by the callback of the text box
    private int _cursorLine;
    private bool _cursorMoved;

    private void InitializeEditor(ShaderHotReload? hotReload)
    {
        if (hotReload is null)
        {
            SetStatus(
                "Shader sources not found. Start the sample inside the repository, or pass the directory as argument.",
                _errorColor
            );
            return;
        }
        hotReload.Reloaded += OnReloaded;
        foreach (var folder in Directory.GetDirectories(hotReload.SourceDirectory).Order())
        {
            var files = Directory.GetFiles(folder, "*.glsl").Order().ToArray();
            if (files.Length > 0)
            {
                _folders.Add((Path.GetFileName(folder), files));
            }
        }
        SetStatus($"Watching {hotReload.SourceDirectory}", _successColor);
        foreach (var file in _folders.SelectMany(f => f.Files))
        {
            if (file.EndsWith(Path.Combine(FirstFile.Split('.', 2)), StringComparison.Ordinal))
            {
                Open(file);
            }
        }
    }

    private void Open(string path)
    {
        if (!_documents.TryGetValue(path, out var document))
        {
            try
            {
                document = new ShaderDocument(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                SetStatus($"Cannot open {Path.GetFileName(path)}: {ex.Message}", _errorColor);
                return;
            }
            _documents.Add(path, document);
        }
        _document = document;
        _cursorLine = 0;
    }

    private void OnReloaded(ShaderReloadReport report)
    {
        var changed = _documents.Values.Where(d => report.ChangedFiles.Contains(d.Name)).ToList();
        _outdated.UnionWith(changed);
        SyncOutdated();

        var files = string.Join(", ", report.ChangedFiles);
        _errors = report.Succeeded ? [] : CompilerError.Parse(_log.Take(), changed);
        if (!report.Succeeded)
        {
            SetStatus(
                $"{files} failed. Still using the previous version: {string.Join(", ", report.Failed)}",
                _errorColor
            );
        }
        else if (report.LayoutChanges.Count > 0)
        {
            SetStatus($"A @code_gen struct changed in {files}. Rebuild the application.", _warningColor);
        }
        else if (report.Reloaded.Count == 0)
        {
            SetStatus($"{files} is not used by this scene.", _warningColor);
        }
        else
        {
            SetStatus($"{files} reloaded: {string.Join(", ", report.Reloaded)}", _successColor);
        }
    }

    private void SetStatus(string status, Vector4 color)
    {
        _status = status;
        _statusColor = color;
    }

    /// <summary>
    /// Loads the files that other applications changed. A file that is still being written is tried
    /// again in the next frame.
    /// </summary>
    private void SyncOutdated()
    {
        _outdated.RemoveWhere(document =>
        {
            try
            {
                document.SyncWithFile();
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        });
    }

    private bool Save(ShaderDocument document, Func<ShaderDocument, bool> save)
    {
        try
        {
            if (save(document))
            {
                return true;
            }
            SetStatus($"{document.Name} was changed by another application.", _warningColor);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _autoSave = false;
            SetStatus($"Cannot save {document.Name}: {ex.Message}", _errorColor);
        }
        _document = document;
        return false;
    }

    private bool SaveAll()
    {
        var saved = true;
        foreach (var document in _documents.Values.Where(d => d.IsDirty))
        {
            saved &= Save(document, d => d.Save());
        }
        return saved;
    }

    /// <summary>
    /// Raises <see cref="CloseConfirmed"/> after the next frame, since the text box may not have received
    /// all typed characters yet. Unsaved edits are saved if <b>Auto</b> is enabled. Otherwise, or if that
    /// fails, the user is asked first.
    /// </summary>
    public void RequestClose() => _closeRequested = true;

    private void AutoSave()
    {
        if (!_autoSave)
        {
            return;
        }
        foreach (var document in _documents.Values)
        {
            if (
                document is { IsDirty: true, HasConflict: false }
                && Environment.TickCount64 - document.LastEditMs > AutoSaveDelayMs
            )
            {
                Save(document, d => d.Save());
            }
        }
    }

    private void DrawCloseDialog(Vector2 displaySize)
    {
        const string title = "Unsaved changes";
        if (_closeRequested)
        {
            _closeRequested = false;
            if (_documents.Values.All(d => !d.IsDirty) || (_autoSave && SaveAll()))
            {
                CloseConfirmed?.Invoke();
                return;
            }
            Gui.OpenPopup(title);
        }
        Gui.SetNextWindowPos(
            displaySize * 0.5f,
            ImGuiCond.Appearing,
            new Vector2(0.5f)
        );
        if (!Gui.BeginPopupModal(title, ImGuiWindowFlags.AlwaysAutoResize))
        {
            return;
        }
        foreach (var document in _documents.Values.Where(d => d.IsDirty))
        {
            Gui.TextUnformatted(document.Name);
        }
        Gui.Separator();
        if (Gui.Button("Save all"))
        {
            Gui.CloseCurrentPopup();
            if (SaveAll())
            {
                CloseConfirmed?.Invoke();
            }
        }
        Gui.SameLine();
        if (Gui.Button("Discard"))
        {
            Gui.CloseCurrentPopup();
            CloseConfirmed?.Invoke();
        }
        Gui.SameLine();
        if (Gui.Button("Cancel"))
        {
            Gui.CloseCurrentPopup();
        }
        Gui.EndPopup();
    }

    private void DrawGui(TextureHandle scene, Vector2 displaySize)
    {
        SyncOutdated();
        AutoSave();

        var editorWidth = MathF.Max(300f, (displaySize.X - FileListWidth) * 0.5f);
        var editorHeight = displaySize.Y - MessagesHeight;
        var viewportX = FileListWidth + editorWidth;

        BeginPanel("Shaders", Vector2.Zero, new Vector2(FileListWidth, displaySize.Y));
        DrawFileList();
        Gui.End();

        BeginPanel(
            _document is null
                ? "Editor###Editor"
                : $"{_document.Name}{(_document.IsDirty ? " *" : "")}###Editor",
            new Vector2(FileListWidth, 0f),
            new Vector2(editorWidth, editorHeight)
        );
        if (_document is not null)
        {
            DrawToolbar(_document);
            DrawTextEditor(_document);
        }
        Gui.End();

        BeginPanel(
            "Messages",
            new Vector2(FileListWidth, editorHeight),
            new Vector2(editorWidth, MessagesHeight)
        );
        DrawMessages();
        Gui.End();

        if (_viewport is not null)
        {
            _viewport.Draw(
                scene,
                new Vector2(viewportX, 0f),
                new Vector2(displaySize.X - viewportX, displaySize.Y)
            );
            if (_viewport.ViewportSize is { Width: > 0, Height: > 0 } size)
            {
                _viewportSize = size;
            }
        }
        DrawCloseDialog(displaySize);

        static void BeginPanel(string title, Vector2 position, Vector2 size)
        {
            Gui.SetNextWindowPos(position, ImGuiCond.Always);
            Gui.SetNextWindowSize(size, ImGuiCond.Always);
            Gui.Begin(title, PanelFlags);
        }
    }

    private void DrawFileList()
    {
        Gui.SetNextItemWidth(-1f);
        Gui.InputTextWithHint("##filter", "Filter", ref _filter, 64);
        foreach (var (folder, files) in _folders)
        {
            var visible = files
                .Where(f =>
                    Path.GetFileName(f).Contains(_filter, StringComparison.OrdinalIgnoreCase)
                )
                .ToArray();
            if (
                visible.Length == 0
                || !Gui.CollapsingHeader(folder, ImGuiTreeNodeFlags.DefaultOpen)
            )
            {
                continue;
            }
            foreach (var file in visible)
            {
                var isDirty = _documents.TryGetValue(file, out var document) && document.IsDirty;
                var label = $"{Path.GetFileNameWithoutExtension(file)}{(isDirty ? " *" : "")}";
                if (Gui.Selectable($"{label}###{file}", _document?.Path == file))
                {
                    Open(file);
                }
            }
        }
    }

    private void DrawToolbar(ShaderDocument document)
    {
        var save = Gui.IsKeyPressed(ImGuiKey.S, false) && Gui.GetIO().KeyCtrl;

        Gui.BeginDisabled(!document.IsDirty);
        save |= Gui.Button("Save (Ctrl+S)");
        Gui.EndDisabled();
        if (save && document.IsDirty)
        {
            Save(document, d => d.Save());
        }

        Gui.SameLine();
        Gui.BeginDisabled(!document.IsModified);
        if (Gui.Button("Revert"))
        {
            Save(document, d => d.Revert());
        }
        Gui.EndDisabled();
        if (Gui.IsItemHovered())
        {
            Gui.SetTooltip("Restores the file as it was when it was opened here, and saves it.");
        }

        Gui.SameLine();
        Gui.Checkbox("Auto", ref _autoSave);
        if (Gui.IsItemHovered())
        {
            Gui.SetTooltip("Saves while typing.");
        }

        if (!document.HasConflict)
        {
            return;
        }
        Gui.TextColored(_warningColor, "Changed by another application.");
        if (Gui.Button("Overwrite"))
        {
            Save(
                document,
                d =>
                {
                    d.Overwrite();
                    return true;
                }
            );
        }
        Gui.SameLine();
        if (Gui.Button("Load file"))
        {
            _outdated.Remove(document);
            Save(
                document,
                d =>
                {
                    d.LoadFile();
                    return true;
                }
            );
        }
    }

    /// <summary>
    /// Draws the text box at its full size inside a scrolling region, so that the line numbers scroll
    /// with it.
    /// </summary>
    private unsafe void DrawTextEditor(ShaderDocument document)
    {
        Gui.BeginChild(
            $"##code{document.Path}",
            Vector2.Zero,
            ImGuiChildFlags.None,
            ImGuiWindowFlags.HorizontalScrollbar
        );
        var padding = Gui.GetStyle().FramePadding;
        var lineHeight = Gui.GetTextLineHeight();
        var charWidth = Gui.CalcTextSize("0").X; // The default font is monospaced
        var gutterWidth = (document.LineCount.ToString().Length + 1) * charWidth;
        var origin = Gui.GetCursorScreenPos();

        DrawLineNumbers();

        Gui.SetCursorScreenPos(origin + new Vector2(gutterWidth, 0f));
        var available = Gui.GetContentRegionAvail();
        var size = new Vector2(
            MathF.Max(available.X, ((document.MaxLineLength + 4) * charWidth) + (2f * padding.X)),
            MathF.Max(available.Y, ((document.LineCount + 1) * lineHeight) + (2f * padding.Y))
        );
        var text = document.Text;
        var capacity = Math.Max(MinTextCapacity, (uint)text.Length * 4);
        if (
            Gui.InputTextMultiline(
                $"##text{document.Version}",
                ref text,
                capacity,
                size,
                ImGuiInputTextFlags.AllowTabInput | ImGuiInputTextFlags.CallbackAlways,
                OnTextBox
            )
        )
        {
            document.Edit(text);
        }

        if (_goToLine is { } target)
        {
            _goToLine = null;
            _cursorMoved = false;
            Gui.SetScrollX(0f);
            Gui.SetScrollY(MathF.Max(0f, (target * lineHeight) - (Gui.GetWindowHeight() * 0.5f)));
        }
        else if (_cursorMoved)
        {
            _cursorMoved = false;
            var top = _cursorLine * lineHeight;
            var bottom = top + (2f * lineHeight);
            var height = Gui.GetWindowHeight() - Gui.GetStyle().ScrollbarSize;
            if (top < Gui.GetScrollY())
            {
                Gui.SetScrollY(top);
            }
            else if (bottom > Gui.GetScrollY() + height)
            {
                Gui.SetScrollY(bottom - height);
            }
        }
        Gui.EndChild();

        void DrawLineNumbers()
        {
            var drawList = Gui.GetWindowDrawList();
            var first = Math.Max(0, (int)(Gui.GetScrollY() / lineHeight));
            var last = Math.Min(
                document.LineCount,
                first + (int)(Gui.GetWindowHeight() / lineHeight) + 2
            );
            for (var i = first; i < last; ++i)
            {
                var isError = _errors.Any(e => e.Document == document && e.Line == i + 1);
                drawList.AddText(
                    origin + new Vector2(0f, padding.Y + (i * lineHeight)),
                    isError
                        ? Gui.GetColorU32(_errorColor)
                        : Gui.GetColorU32(ImGuiCol.TextDisabled),
                    (i + 1).ToString()
                );
            }
        }
    }

    private unsafe int OnTextBox(ImGuiInputTextCallbackData* data)
    {
        var text = new ReadOnlySpan<byte>(data->Buf, data->BufTextLen);
        var cursorLine = text[..data->CursorPos].Count((byte)'\n');
        if (cursorLine != _cursorLine)
        {
            _cursorLine = cursorLine;
            _cursorMoved = true;
        }
        return 0;
    }

    private void DrawMessages()
    {
        Gui.PushStyleColor(ImGuiCol.Text, _statusColor);
        Gui.TextWrapped(_status.Replace("%", "%%"));
        Gui.PopStyleColor();
        for (var i = 0; i < _errors.Count; ++i)
        {
            var error = _errors[i];
            if (error.Document is null)
            {
                Gui.TextWrapped(error.Message.Replace("%", "%%"));
                continue;
            }
            if (Gui.Selectable($"Line {error.Line}: {error.Message}##{i}"))
            {
                Open(error.Document.Path);
                _goToLine = error.Line;
            }
            if (Gui.IsItemHovered())
            {
                Gui.SetTooltip($"{error.Document.Name}\n{error.Message}".Replace("%", "%%"));
            }
        }
    }
}
