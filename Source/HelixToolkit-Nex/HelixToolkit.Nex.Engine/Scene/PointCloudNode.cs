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
            Entity.Update(
                value,
                static (ref PointDrawInfo comp, Geometry? v) => comp.Geometry = v
            );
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
            Entity.Update(
                value,
                static (ref PointDrawInfo comp, bool v) => comp.Hitable = v
            );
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
            Entity.Update(
                value,
                static (ref PointDrawInfo comp, bool v) => comp.Cullable = v
            );
        }
    }

    /// <summary>
    /// Gets or sets the compute shader that moves and recolors the points on the GPU, or <c>null</c>.
    /// The node does not dispose it.
    /// </summary>
    public PointCompute? Compute
    {
        get => Entity.Get<PointDrawInfo>().Compute;
        set
        {
            Entity.Update(
                value,
                static (ref PointDrawInfo comp, PointCompute? v) => comp.Compute = v
            );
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
            Entity.Update(
                value,
                static (ref PointDrawInfo comp, RenderSpace v) => comp.RenderSpace = v
            );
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
            Entity.Update(
                value,
                static (ref PointDrawInfo comp, string v) => comp.PointMaterialTypeName = v
            );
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
            Entity.Update(
                value,
                static (ref PointDrawInfo comp, float v) => comp.PointSize = v
            );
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
            Entity.Update(
                value,
                static (ref PointDrawInfo comp, Color4 v) => comp.PointColor = v
            );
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
            Entity.Update(
                value,
                static (ref PointDrawInfo comp, TextureRef v) => comp.Texture = v
            );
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
            Entity.Update(
                value,
                static (ref PointDrawInfo comp, SamplerRef v) => comp.Sampler = v
            );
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
