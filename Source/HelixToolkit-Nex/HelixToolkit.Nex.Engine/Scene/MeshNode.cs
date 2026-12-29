using HelixToolkit.Nex.Rendering.Components;

namespace HelixToolkit.Nex.Scene;

/// <summary>
/// A scene node that wraps a <see cref="MeshDrawInfo"/>, exposing all of its
/// properties individually so callers never need to manage the component directly.
/// </summary>
public class MeshNode : Node
{
    public MeshNode(World world, string name)
        : base(world, name)
    {
        Entity.Set(MeshDrawInfo.Empty);
        IsRenderable = true;
    }

    public MeshNode(World world, string name, MeshDrawInfo meshComponent)
        : this(world, name, ref meshComponent)
    {
    }

    public MeshNode(World world, string name, ref MeshDrawInfo meshComponent)
    : this(world, name)
    {
        Entity.Set(ref meshComponent);
    }
    /// <summary>
    /// Gets or sets the geometry resource.
    /// </summary>
    public Geometry? Geometry
    {
        get => Entity.Get<MeshDrawInfo>().Geometry;
        set
        {
            Entity.Update(
                value,
                static (ref MeshDrawInfo comp, Geometry? v) => comp.Geometry = v
            );
        }
    }

    /// <summary>
    /// Gets or sets the PBR material properties.
    /// </summary>
    public PBRMaterialProperties? MaterialProperties
    {
        get => Entity.Get<MeshDrawInfo>().MaterialProperties;
        set
        {
            Entity.Update(
                value,
                static (ref MeshDrawInfo comp, PBRMaterialProperties? v) => comp.MaterialProperties = v
            );
        }
    }

    /// <summary>
    /// Gets or sets the instancing data.
    /// </summary>
    public Instancing? Instancing
    {
        get => Entity.Get<MeshDrawInfo>().Instancing;
        set
        {
            Entity.Update(
                value,
                static (ref MeshDrawInfo comp, Instancing? v) => comp.Instancing = v
            );
        }
    }

    /// <summary>
    /// Gets or sets the bone skinning data. Skinned meshes are skinned on the GPU ahead of
    /// rendering and are never frustum culled.
    /// </summary>
    public Skinning? Skinning
    {
        get => Entity.Get<MeshDrawInfo>().Skinning;
        set
        {
            Entity.Update(
                value,
                static (ref MeshDrawInfo comp, Skinning? v) => comp.Skinning = v
            );
        }
    }

    /// <summary>
    /// Gets or sets the morph target weights binding. The morph targets of the geometry are applied
    /// on the GPU ahead of rendering (before skinning), and morphed meshes are never frustum culled.
    /// </summary>
    public Morphing? Morphing
    {
        get => Entity.Get<MeshDrawInfo>().Morphing;
        set
        {
            Entity.Update(
                value,
                static (ref MeshDrawInfo comp, Morphing? v) => comp.Morphing = v
            );
        }
    }

    /// <summary>
    /// Gets or sets whether this mesh can be culled.
    /// </summary>
    public bool Cullable
    {
        get => Entity.Get<MeshDrawInfo>().Cullable;
        set
        {
            Entity.Update(
                value,
                static (ref MeshDrawInfo comp, bool v) => comp.Cullable = v
            );
        }
    }

    /// <summary>
    /// Gets or sets whether this mesh can be hit-tested.
    /// </summary>
    public bool Hitable
    {
        get => Entity.Get<MeshDrawInfo>().Hitable;
        set
        {
            Entity.Update(
                value,
                static (ref MeshDrawInfo comp, bool v) => comp.Hitable = v
            );
        }
    }

    /// <summary>
    /// Gets or sets whether this mesh casts shadows when a <see cref="ShadowMapNode"/> is in the
    /// pipeline. Defaults to <see langword="true"/>. The mesh still receives shadows either way.
    /// </summary>
    public bool CastShadow
    {
        get => Entity.Get<MeshDrawInfo>().CastShadow;
        set
        {
            Entity.Update(
                value,
                static (ref MeshDrawInfo comp, bool v) => comp.CastShadow = v
            );
        }
    }

    /// <summary>
    /// Gets or sets whether the cross section planes (<see cref="RenderContext.CrossSection"/>) cut this
    /// mesh. Defaults to <see langword="true"/>.
    /// </summary>
    public bool Clippable
    {
        get => Entity.Get<MeshDrawInfo>().Clippable;
        set
        {
            Entity.Update(
                value,
                static (ref MeshDrawInfo comp, bool v) => comp.Clippable = v
            );
        }
    }

    /// <summary>
    /// Gets or sets whether the cuts through this mesh are filled. Defaults to <see langword="true"/>.
    /// Turn it off for open meshes, whose caps would be wrong.
    /// </summary>
    public bool HasCrossSectionCap
    {
        get => Entity.Get<MeshDrawInfo>().HasCrossSectionCap;
        set
        {
            Entity.Update(
                value,
                static (ref MeshDrawInfo comp, bool v) => comp.HasCrossSectionCap = v
            );
        }
    }

    /// <summary>
    /// Gets whether the underlying <see cref="MeshDrawInfo"/> is valid
    /// (has both geometry and material assigned).
    /// </summary>
    public bool IsMeshValid => Entity.Get<MeshDrawInfo>().Valid;

    /// <summary>
    /// Marks this mesh as transparent by adding the <see cref="TransparentComponent"/> tag.
    /// </summary>
    public bool IsTransparent
    {
        get => Entity.Has<TransparentComponent>();
        set
        {
            if (value)
            {
                Entity.Tag<TransparentComponent>();
            }
            else
            {
                Entity.Remove<TransparentComponent>();
            }
        }
    }

    /// <summary>
    /// Marks this mesh as an alpha mask by adding the <see cref="AlphaMaskComponent"/> tag.
    /// </summary>
    public bool IsAlphaMask
    {
        get => Entity.Has<AlphaMaskComponent>();
        set
        {
            if (value)
            {
                Entity.Tag<AlphaMaskComponent>();
            }
            else
            {
                Entity.Remove<AlphaMaskComponent>();
            }
        }
    }
}
