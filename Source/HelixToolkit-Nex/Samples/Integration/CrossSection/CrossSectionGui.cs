using System.Numerics;
using HelixToolkit.Nex.Maths;
using HelixToolkit.Nex.Rendering;
using HelixToolkit.Nex.Rendering.Gizmos;
using ImGuiNET;
using Gui = ImGuiNET.ImGui;
using TextureHandle = HelixToolkit.Nex.Handle<HelixToolkit.Nex.Graphics.Texture>;

namespace CrossSection;

/// <summary>The control panel, the viewport and the gizmo drag.</summary>
internal sealed partial class CrossSectionDemo
{
    private const float PanelWidth = 320f;

    private static readonly (string Label, Vector3 Normal)[] _alignments =
    [
        ("+X", Vector3.UnitX),
        ("-X", -Vector3.UnitX),
        ("+Y", Vector3.UnitY),
        ("-Y", -Vector3.UnitY),
        ("+Z", Vector3.UnitZ),
        ("-Z", -Vector3.UnitZ),
    ];

    private void DrawGui(TextureHandle offscreenTexture, float width, float height)
    {
        Gui.SetNextWindowPos(Vector2.Zero, ImGuiCond.Always);
        Gui.SetNextWindowSize(new Vector2(PanelWidth, height), ImGuiCond.Always);
        const ImGuiWindowFlags Flags =
            ImGuiWindowFlags.NoResize
            | ImGuiWindowFlags.NoMove
            | ImGuiWindowFlags.NoCollapse
            | ImGuiWindowFlags.NoBringToFrontOnFocus;
        if (Gui.Begin("Cross Section", Flags))
        {
            DrawPlanes();
            DrawActivePlane();
            DrawCutSurfaces();
            DrawParts();
            Gui.SeparatorText("Picking");
            Gui.TextWrapped(_pickInfo);
            Gui.SeparatorText("Mouse");
            Gui.BulletText("Left drag a handle: move the plane");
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

    private void DrawPlanes()
    {
        var config = Config;
        var enabled = config.Enabled;
        if (Gui.Checkbox("Cut the scene", ref enabled))
        {
            config.Enabled = enabled;
        }
        Gui.SameLine();
        Gui.Checkbox("Plane frames", ref _showOutlines);

        Gui.SeparatorText("Planes");
        for (var i = 0; i < _planes.Length; ++i)
        {
            Gui.PushID(i);
            Gui.Checkbox("##Enabled", ref _planes[i].Enabled);
            Gui.SameLine();
            if (Gui.RadioButton(_planes[i].Name, _activePlane == i))
            {
                SelectPlane(i);
            }
            Gui.PopID();
        }
    }

    private void DrawActivePlane()
    {
        var plane = _planes[_activePlane];
        Gui.SeparatorText($"Edit: {plane.Name}");
        if (Gui.RadioButton("Move", _gizmoMode == GizmoMode.Translate))
        {
            SetGizmoMode(GizmoMode.Translate);
        }
        Gui.SameLine();
        if (Gui.RadioButton("Rotate", _gizmoMode == GizmoMode.Rotate))
        {
            SetGizmoMode(GizmoMode.Rotate);
        }

        var offset = plane.Offset;
        if (Gui.SliderFloat("Offset", ref offset, -5f, 5f))
        {
            plane.Offset = offset;
        }
        Gui.Text("Keep");
        foreach (var (label, normal) in _alignments)
        {
            Gui.SameLine();
            if (Gui.SmallButton(label))
            {
                plane.Align(normal);
            }
        }
        if (Gui.Button("Flip"))
        {
            plane.Flip();
        }
        Gui.SameLine();
        Gui.Checkbox("Sweep", ref _sweep);
    }

    private void DrawCutSurfaces()
    {
        var config = Config;
        Gui.SeparatorText("Cut surfaces");
        var showCaps = config.ShowCaps;
        if (Gui.Checkbox("Fill", ref showCaps))
        {
            config.ShowCaps = showCaps;
        }
        Gui.SameLine();
        var clipShadows = config.ClipShadows;
        if (Gui.Checkbox("Cut the shadows", ref clipShadows))
        {
            config.ClipShadows = clipShadows;
        }

        var ownColor = config.CapColor is not null;
        if (Gui.Checkbox("One color for all parts", ref ownColor))
        {
            config.CapColor = ownColor ? new Color4(0.7f, 0.15f, 0.1f, 1f) : default(Color4?);
        }
        if (config.CapColor is { } capColor && EditColor("Fill color", ref capColor))
        {
            config.CapColor = capColor;
        }

        var spacing = config.HatchSpacing;
        if (Gui.SliderFloat("Hatch spacing", ref spacing, 0f, 40f, spacing > 0 ? "%.0f px" : "Off"))
        {
            config.HatchSpacing = spacing;
        }
        var lineWidth = config.HatchWidth;
        if (Gui.SliderFloat("Hatch width", ref lineWidth, 0.5f, 8f, "%.1f px"))
        {
            config.HatchWidth = lineWidth;
        }
        var hatchColor = config.HatchColor;
        if (EditColor("Hatch color", ref hatchColor))
        {
            config.HatchColor = hatchColor;
        }
    }

    private void DrawParts()
    {
        Gui.SeparatorText("Parts");
        var cutShaft = _shaft!.Clippable;
        if (Gui.Checkbox("Cut the shaft", ref cutShaft))
        {
            _shaft.Clippable = cutShaft;
        }
        // Shows why open meshes should opt out: their caps are wrong
        var fillBand = _band!.HasCrossSectionCap;
        if (Gui.Checkbox("Fill the open sheet (wrong)", ref fillBand))
        {
            _band.HasCrossSectionCap = fillBand;
        }
    }

    private static bool EditColor(string label, ref Color4 color)
    {
        var rgb = new Vector3(color.Red, color.Green, color.Blue);
        if (!Gui.ColorEdit3(label, ref rgb, ImGuiColorEditFlags.Float))
        {
            return false;
        }
        color = new Color4(rgb.X, rgb.Y, rgb.Z, 1f);
        return true;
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
        }
    }
}
