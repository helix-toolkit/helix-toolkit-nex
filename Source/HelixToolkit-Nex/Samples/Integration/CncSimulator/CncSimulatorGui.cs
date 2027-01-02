using System.Numerics;
using HelixToolkit.Nex.Rendering;
using ImGuiNET;
using Gui = ImGuiNET.ImGui;
using TextureHandle = HelixToolkit.Nex.Handle<HelixToolkit.Nex.Graphics.Texture>;

namespace CncSimulator;

/// <summary>The control panel and the viewport.</summary>
internal sealed partial class CncSimulatorDemo
{
    private const float PanelWidth = 340f;

    /// <summary>The width of the tool path in logical pixels.</summary>
    private const float PathThickness = 1.5f;

    /// <summary>How many lines of the program are shown before the current one, if there is enough space.</summary>
    private const int LinesBefore = 6;

    private static readonly Vector4 _errorColor = new(1f, 0.35f, 0.3f, 1f);
    private static readonly Vector4 _currentLineColor = new(1f, 0.85f, 0.3f, 1f);
    private static readonly Vector4 _otherLineColor = new(0.5f, 0.5f, 0.5f, 1f);

    private void DrawGui(TextureHandle offscreenTexture, float width, float height)
    {
        Gui.SetNextWindowPos(Vector2.Zero, ImGuiCond.Always);
        Gui.SetNextWindowSize(new Vector2(PanelWidth, height), ImGuiCond.Always);
        const ImGuiWindowFlags Flags =
            ImGuiWindowFlags.NoResize
            | ImGuiWindowFlags.NoMove
            | ImGuiWindowFlags.NoCollapse
            | ImGuiWindowFlags.NoBringToFrontOnFocus;
        if (Gui.Begin("CNC Simulator", Flags))
        {
            DrawPrograms();
            if (_program is not null)
            {
                DrawControls();
                DrawPosition();
                DrawStock();
                DrawCode();
            }
        }
        Gui.End();

        // Renders with all pixels of the display. The scale changes when the window moves to another one.
        _viewport!.DpiScale = _imGuiRenderer!.DisplayScale;
        _pathNode!.LineThickness = PathThickness * _imGuiRenderer.DisplayScale;
        _viewport.Draw(
            offscreenTexture,
            new Vector2(PanelWidth, 0),
            new Vector2(width - PanelWidth, height)
        );
        if (_viewport.ViewportSize is { Width: > 0, Height: > 0 } size)
        {
            _viewportSize = size;
        }
    }

    private void DrawPrograms()
    {
        Gui.SeparatorText("Program");
        for (var i = 0; i < _programPaths.Length; ++i)
        {
            if (i > 0)
            {
                Gui.SameLine();
            }
            Gui.PushID(i); // Your own file can have the same name as a sample
            if (Gui.Button(Path.GetFileNameWithoutExtension(_programPaths[i])))
            {
                Load(_programPaths[i]);
            }
            Gui.PopID();
        }
        if (_error is not null)
        {
            DrawError(_error);
        }
    }

    private void DrawControls()
    {
        var machine = _machine!;
        Gui.SeparatorText("Machine");
        Gui.BeginDisabled(machine.IsFinished);
        if (Gui.Button(_isRunning ? "Pause" : "Run", new Vector2(80f, 0f)))
        {
            _isRunning = !_isRunning;
        }
        Gui.EndDisabled();
        Gui.SameLine();
        if (Gui.Button("Start over"))
        {
            Start(_program!);
        }
        Gui.SameLine();
        Gui.Checkbox("Stop at a crash", ref _stopAtCrash);
        Gui.SliderFloat("Speed", ref _speed, 0.25f, 50f, "%.2fx", ImGuiSliderFlags.Logarithmic);
        Gui.SetItemTooltip("The machine slows down if the cuts take longer.");
        Gui.ProgressBar((float)machine.MoveIndex / Math.Max(1, _program!.Moves.Count), new Vector2(-1f, 0f));

        Gui.Checkbox("Machine", ref _showMachine);
        Gui.SameLine();
        Gui.Checkbox("Tool path", ref _showPath);
        Gui.SameLine();
        Gui.Checkbox("Wireframe", ref _renderContext!.RenderParams.EnableGlobalWireframe);
    }

    private void DrawPosition()
    {
        var position = _machine!.Position;
        Gui.SeparatorText("Position");
        Gui.Text($"X {position.X,8:F3}   Y {position.Y,8:F3}   Z {position.Z,8:F3}");
        if (_machine.Move is { } move)
        {
            Gui.Text(move.Tool.Name);
            Gui.Text(move.IsRapid ? "Rapid" : $"Feed {move.Speed:F0} mm/min");
        }
        var time = TimeSpan.FromSeconds(_machine.Seconds);
        Gui.Text($"Machine time {(int)time.TotalHours}:{time:mm\\:ss}");
    }

    private void DrawStock()
    {
        Gui.SeparatorText("Stock");
        var (cutter, machine) = (_cutter!, _machine!);
        Gui.Text($"Removed {(cutter.OriginalVolume - cutter.Volume) / 1000.0:F2} cm3");
        Gui.Text($"{cutter.Stock.TriangleCount:N0} triangles, last cut {machine.CutMilliseconds:F0} ms");
        Gui.Text($"{cutter.ReadyMoves} moves cut ahead");
        if (machine.Crashes.Count > 0)
        {
            DrawError($"Crash: the rapid move in line {machine.Crashes[^1].Line + 1} went through the stock.");
        }
        if (machine.Skipped.Count > 0)
        {
            DrawError($"{machine.Skipped.Count} moves could not be cut, the last one in line {machine.Skipped[^1].Line + 1}.");
        }
        if (cutter.Error is { } error)
        {
            DrawError(error);
        }
    }

    private void DrawCode()
    {
        Gui.SeparatorText("G-code");
        Gui.TextUnformatted(_program!.Name);
        var lines = _program.Lines;
        var current = _machine!.Move?.Line ?? 0;
        var count = Math.Max(1, (int)(Gui.GetContentRegionAvail().Y / Gui.GetTextLineHeightWithSpacing()));
        var first = Math.Clamp(current - Math.Min(LinesBefore, count / 2), 0, Math.Max(0, lines.Count - count));
        for (var i = first; i < Math.Min(lines.Count, first + count); ++i)
        {
            DrawText($"{i + 1,5}  {lines[i]}", i == current ? _currentLineColor : _otherLineColor);
        }
    }

    private static void DrawError(string message)
    {
        Gui.PushTextWrapPos();
        DrawText(message, _errorColor);
        Gui.PopTextWrapPos();
    }

    /// <summary>
    /// Draws text that is not our own. The other methods of ImGui take a format, where a percent sign is special.
    /// </summary>
    private static void DrawText(string text, Vector4 color)
    {
        Gui.PushStyleColor(ImGuiCol.Text, color);
        Gui.TextUnformatted(text);
        Gui.PopStyleColor();
    }
}
