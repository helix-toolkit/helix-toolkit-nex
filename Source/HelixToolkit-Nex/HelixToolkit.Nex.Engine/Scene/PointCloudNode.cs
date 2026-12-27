using HelixToolkit.Nex.Rendering.Components;

namespace HelixToolkit.Nex.Scene;

/// <summary>
/// A scene node that wraps a <see cref="PointDrawInfo"/>, exposing all of its
/// properties individually so callers never need to manage the component directly.
/// </summary>
public class PointCloudNode : Node
{
    public PointCloudNode(World world, string name)
        : base(world, name)
    {
        Entity.Set(
            new PointDrawInfo()
            {
                Cullable = true,
                Hitable = true,
                PointMaterialTypeName = "Default",
            }
        );
        IsRenderable = true;
    }

    public PointCloudNode(World world, string name, PointDrawInfo component)
        : this(world, name, ref component) { }

    public PointCloudNode(World world, string name, ref PointDrawInfo component)
        : this(world, name)
    {
        Entity.Set(ref component);
    }

    /// <summary>
    /// Gets or sets the point cloud geometry.
    /// </summary>
    public Geometry? Geometry
    {
        get => Entity.Get<PointDrawInfo>().Geometry;
        set
        {
            Entity.Update<PointDrawInfo>((ref PointDrawInfo comp) => comp.Geometry = value);
        }
    }

    /// <summary>
    /// Gets or sets whether this point cloud can be hit-tested.
    /// </summary>
    public bool Hitable
    {
        get => Entity.Get<PointDrawInfo>().Hitable;
        set
        {
            Entity.Update<PointDrawInfo>((ref PointDrawInfo comp) => comp.Hitable = value);
        }
    }

    /// <summary>
    /// Gets or sets whether this point cloud can be frustum-culled.
    /// </summary>
    public bool Cullable
    {
        get => Entity.Get<PointDrawInfo>().Cullable;
        set
        {
            Entity.Update<PointDrawInfo>((ref PointDrawInfo comp) => comp.Cullable = value);
        }
    }

    /// <summary>
    /// Gets or sets whether the point size is a fixed screen-space pixel size or a world-space
    /// diameter projected to screen space.
    /// </summary>
    public RenderSpace RenderSpace
    {
        get => Entity.Get<PointDrawInfo>().RenderSpace;
        set
        {
            Entity.Update<PointDrawInfo>((ref PointDrawInfo comp) => comp.RenderSpace = value);
        }
    }

    /// <summary>
    /// Gets or sets the point material name used for shader lookup.
    /// </summary>
    public string PointMaterialName
    {
        get => Entity.Get<PointDrawInfo>().PointMaterialTypeName;
        set
        {
            Entity.Update<PointDrawInfo>((ref PointDrawInfo comp) => comp.PointMaterialTypeName = value);
        }
    }

    /// <summary>
    /// Gets or sets the size of each point.
    /// </summary>
    public float Size
    {
        get => Entity.Get<PointDrawInfo>().PointSize;
        set
        {
            Entity.Update<PointDrawInfo>((ref PointDrawInfo comp) => comp.PointSize = value);
        }
    }

    /// <summary>
    /// Gets or sets the default color for all points when vertex colors are not provided.
    /// </summary>
    public Color4 Color
    {
        get => Entity.Get<PointDrawInfo>().PointColor;
        set
        {
            Entity.Update<PointDrawInfo>((ref PointDrawInfo comp) => comp.PointColor = value);
        }
    }

    /// <summary>
    /// Gets or sets the bindless texture used for rendering.
    /// </summary>
    public TextureRef Texture
    {
        get => Entity.Get<PointDrawInfo>().Texture;
        set
        {
            Entity.Update<PointDrawInfo>((ref PointDrawInfo comp) => comp.Texture = value);
        }
    }

    /// <summary>
    /// Gets or sets the bindless sampler used for rendering.
    /// </summary>
    public SamplerRef Sampler
    {
        get => Entity.Get<PointDrawInfo>().Sampler;
        set
        {
            Entity.Update<PointDrawInfo>((ref PointDrawInfo comp) => comp.Sampler = value);
        }
    }

    /// <summary>
    /// Gets the number of valid points.
    /// </summary>
    public int PointCount => Entity.Get<PointDrawInfo>().PointCount;

    /// <summary>
    /// Gets whether the underlying <see cref="PointDrawInfo"/> has valid point data.
    /// </summary>
    public bool IsPointCloudValid => Entity.Get<PointDrawInfo>().Valid;
}
