using HelixToolkit.Nex.Rendering.Components;

namespace HelixToolkit.Nex.Scene;

/// <summary>
/// A scene node that wraps a <see cref="LineDrawInfo"/>, exposing all of its
/// properties individually so callers never need to manage the component directly.
/// <para>
/// Line geometry is always a LINE LIST of disjoint 2-vertex segments: the vertex buffer
/// holds pairs [A0,A1, B0,B1, ...] and <c>LineCount = Vertices.Count / 2</c>.
/// </para>
/// </summary>
public class LineNode : Node
{
    public LineNode(World world, string name)
        : base(world, name)
    {
        // LineDrawInfo.Valid requires a non-empty LineMaterialName, so default it to
        // "Default" so a freshly created LineNode with geometry is immediately valid.
        Entity.Set(
            new LineDrawInfo
            {
                LineMaterialTypeName = "Default",
                Cullable = true,
                Hitable = true,
            }
        );
        IsRenderable = true;
    }

    public LineNode(World world, string name, LineDrawInfo component)
        : this(world, name, ref component) { }

    public LineNode(World world, string name, ref LineDrawInfo component)
        : this(world, name)
    {
        Entity.Set(ref component);
    }

    /// <summary>
    /// Gets or sets the line geometry. Must be a line list of disjoint 2-vertex segments.
    /// </summary>
    public Geometry? Geometry
    {
        get => Entity.Get<LineDrawInfo>().Geometry;
        set
        {
            Entity.Update(
                value,
                static (ref LineDrawInfo comp, Geometry? v) => comp.Geometry = v
            );
        }
    }

    /// <summary>
    /// Gets or sets the line color used when vertex colors are not provided.
    /// </summary>
    public Color4 LineColor
    {
        get => Entity.Get<LineDrawInfo>().LineColor;
        set
        {
            Entity.Update(
                value,
                static (ref LineDrawInfo comp, Color4 v) => comp.LineColor = v
            );
        }
    }

    /// <summary>
    /// Gets or sets the line width/thickness, interpreted according to <see cref="RenderSpace"/>.
    /// The resolved screen-space pixel width is clamped by the shader to [1, 64].
    /// </summary>
    public float LineThickness
    {
        get => Entity.Get<LineDrawInfo>().LineThickness;
        set
        {
            Entity.Update(
                value,
                static (ref LineDrawInfo comp, float v) => comp.LineThickness = v
            );
        }
    }

    /// <summary>
    /// Gets or sets whether <see cref="LineThickness"/> is a fixed screen-space pixel width or a
    /// world-space diameter projected to screen space.
    /// </summary>
    public RenderSpace RenderSpace
    {
        get => Entity.Get<LineDrawInfo>().RenderSpace;
        set
        {
            Entity.Update(
                value,
                static (ref LineDrawInfo comp, RenderSpace v) => comp.RenderSpace = v
            );
        }
    }

    /// <summary>
    /// Gets or sets the shape of segment ends that are not connected to another segment.
    /// </summary>
    public LineCap Cap
    {
        get => Entity.Get<LineDrawInfo>().Cap;
        set
        {
            Entity.Update(
                value,
                static (ref LineDrawInfo comp, LineCap v) => comp.Cap = v
            );
        }
    }

    /// <summary>
    /// Gets or sets how connected segments (end vertex of one equal to the start vertex of the
    /// next) are joined.
    /// </summary>
    public LineJoin Join
    {
        get => Entity.Get<LineDrawInfo>().Join;
        set
        {
            Entity.Update(
                value,
                static (ref LineDrawInfo comp, LineJoin v) => comp.Join = v
            );
        }
    }

    /// <summary>
    /// Gets or sets the miter length / line width ratio above which miter joins fall back to bevel.
    /// </summary>
    public float MiterLimit
    {
        get => Entity.Get<LineDrawInfo>().MiterLimit;
        set
        {
            Entity.Update(
                value,
                static (ref LineDrawInfo comp, float v) => comp.MiterLimit = v
            );
        }
    }

    /// <summary>
    /// Gets or sets the bindless texture used when rendering the line.
    /// </summary>
    public TextureRef Texture
    {
        get => Entity.Get<LineDrawInfo>().Texture;
        set
        {
            Entity.Update(
                value,
                static (ref LineDrawInfo comp, TextureRef v) => comp.Texture = v
            );
        }
    }

    /// <summary>
    /// Gets or sets the bindless sampler used when rendering the line.
    /// </summary>
    public SamplerRef Sampler
    {
        get => Entity.Get<LineDrawInfo>().Sampler;
        set
        {
            Entity.Update(
                value,
                static (ref LineDrawInfo comp, SamplerRef v) => comp.Sampler = v
            );
        }
    }

    /// <summary>
    /// Gets or sets the line material name used for shader lookup.
    /// </summary>
    public string? LineMaterialName
    {
        get => Entity.Get<LineDrawInfo>().LineMaterialTypeName;
        set
        {
            Entity.Update(
                value,
                static (ref LineDrawInfo comp, string? v) => comp.LineMaterialTypeName = v ?? string.Empty
            );
        }
    }

    /// <summary>
    /// Gets or sets whether this line object can be hit-tested via GPU picking.
    /// </summary>
    public bool Hitable
    {
        get => Entity.Get<LineDrawInfo>().Hitable;
        set
        {
            Entity.Update(
                value,
                static (ref LineDrawInfo comp, bool v) => comp.Hitable = v
            );
        }
    }

    /// <summary>
    /// Gets or sets whether this line object is cullable.
    /// </summary>
    public bool Cullable
    {
        get => Entity.Get<LineDrawInfo>().Cullable;
        set
        {
            Entity.Update(
                value,
                static (ref LineDrawInfo comp, bool v) => comp.Cullable = v
            );
        }
    }

    /// <summary>
    /// Gets the number of line segments (Vertices.Count / 2).
    /// </summary>
    public int LineCount => Entity.Get<LineDrawInfo>().LineCount;

    /// <summary>
    /// Gets whether the underlying <see cref="LineDrawInfo"/> has valid line data.
    /// </summary>
    public bool IsLineValid => Entity.Get<LineDrawInfo>().Valid;
}
