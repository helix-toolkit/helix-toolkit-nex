using System.Numerics;
using HelixToolkit.Nex.Rendering;
using HelixToolkit.Nex.Rendering.Gizmos;
using ImGuiNET;
using Gui = ImGuiNET.ImGui;
using TextureHandle = HelixToolkit.Nex.Handle<HelixToolkit.Nex.Graphics.Texture>;

namespace CraterCutting;

/// <summary>The control panel, the viewport and the gizmo drag.</summary>
internal sealed partial class CraterCuttingDemo
{
    private const float PanelWidth = 320f;

    private void DrawGui(TextureHandle offscreenTexture, float width, float height)
    {
        Gui.SetNextWindowPos(Vector2.Zero, ImGuiCond.Always);
        Gui.SetNextWindowSize(new Vector2(PanelWidth, height), ImGuiCond.Always);
        const ImGuiWindowFlags Flags =
            ImGuiWindowFlags.NoResize
            | ImGuiWindowFlags.NoMove
            | ImGuiWindowFlags.NoCollapse
            | ImGuiWindowFlags.NoBringToFrontOnFocus;
        if (Gui.Begin("Crater Mesh Cutting", Flags))
        {
            DrawOperation();
            DrawTool();
            DrawResult();
            Gui.SeparatorText("Mouse");
            Gui.BulletText("Left drag a handle: move the tool");
            Gui.BulletText("Right drag: orbit");
            Gui.BulletText("Middle drag: pan");
            Gui.BulletText("Wheel: zoom");
        }
        Gui.End();

        _viewport!.Draw(
            offscreenTexture,
            new Vector2(PanelWidth, 0),
            new Vector2(width - PanelWidth, height)
        );
        if (_viewport.ViewportSize is { Width: > 0, Height: > 0 } size)
        {
            _viewportSize = size;
        }
        UpdateGizmoDrag();
    }

    private void DrawOperation()
    {
        Gui.SeparatorText("Operation");
        foreach (var operation in Enum.GetValues<CutOperation>())
        {
            if (Gui.RadioButton(operation.ToString(), _operation == operation))
            {
                _operation = operation;
                _cutter!.Invalidate();
            }
        }
    }

    private void DrawTool()
    {
        Gui.SeparatorText("Tool");
        Gui.BeginDisabled(_operation == CutOperation.Split);
        for (var i = 0; i < _tools.Count; ++i)
        {
            if (i > 0)
            {
                Gui.SameLine();
            }
            if (Gui.RadioButton(_tools[i].Name, _activeTool == i))
            {
                SelectTool(i);
            }
        }
        var size = _tool.Size;
        if (Gui.SliderFloat("Size", ref size, 0.3f, 2f))
        {
            _tool.Size = size;
            _cutter!.Invalidate();
        }
        Gui.Checkbox("Show the tool", ref _showTool);
        Gui.EndDisabled();

        if (Gui.RadioButton("Move", _gizmoMode == GizmoMode.Translate))
        {
            SetGizmoMode(GizmoMode.Translate);
        }
        Gui.SameLine();
        if (Gui.RadioButton("Rotate", _gizmoMode == GizmoMode.Rotate))
        {
            SetGizmoMode(GizmoMode.Rotate);
        }
        Gui.SameLine();
        Gui.Checkbox("Animate", ref _animate);
    }

    private void DrawResult()
    {
        Gui.SeparatorText("Result");
        if (Gui.Button("Keep this result"))
        {
            KeepResult();
        }
        Gui.SetItemTooltip("The next cuts start from it. A split keeps the part below the plane.");
        Gui.SameLine();
        if (Gui.Button("Start over"))
        {
            _cutter!.Reset();
        }
        Gui.Checkbox("Wireframe", ref _renderContext!.RenderParams.EnableGlobalWireframe);

        if (_result is { } result)
        {
            var triangles = result.Main.TriangleCount + (result.Front?.TriangleCount ?? 0);
            Gui.Text($"{triangles:N0} triangles in {result.Milliseconds:F1} ms");
        }
        if (_cutter!.Error is { } error)
        {
            Gui.TextWrapped(error);
        }
    }

    /// <summary>
    /// Continues a drag that a click on a handle has started.
    /// </summary>
    private void UpdateGizmoDrag()
    {
        if (!_gizmos!.IsDragging)
        {
            return;
        }
        if (!Gui.GetIO().MouseDown[0])
        {
            _gizmos.EndDrag();
            return;
        }
        var pointer = _viewport!.RelativePointer;
        if (_renderContext!.TryUnProject(pointer.X, pointer.Y, out var ray))
        {
            _gizmos.UpdateDrag(ray, out _);
            _cutter!.Invalidate();
        }
    }
}
