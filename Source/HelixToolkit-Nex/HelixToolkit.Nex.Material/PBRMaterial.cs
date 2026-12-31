using HelixToolkit.Nex.Shaders.Frag;

namespace HelixToolkit.Nex.Material;

public readonly struct MaterialTypeId(uint id)
    : IComparable<MaterialTypeId>,
        IEquatable<MaterialTypeId>
{
    public readonly uint Id { get; } = id;

    public int CompareTo(MaterialTypeId other)
    {
        return Id.CompareTo(other.Id);
    }

    public readonly bool Equals(MaterialTypeId other) => Id == other.Id;

    public override readonly bool Equals(object? obj) =>
        obj is MaterialTypeId other && Equals(other);

    public override readonly int GetHashCode() => Id.GetHashCode();

    public static bool operator ==(MaterialTypeId left, MaterialTypeId right) =>
        left.Id == right.Id;

    public static bool operator !=(MaterialTypeId left, MaterialTypeId right) =>
        left.Id != right.Id;

    public static implicit operator uint(MaterialTypeId id) => id.Id;

    public static implicit operator MaterialTypeId(uint id) => new(id);

    public static implicit operator MaterialTypeId(int id) => new((uint)id);

    public static implicit operator MaterialTypeId(PBRShadingMode mode) => new((uint)mode);

    public override string ToString() => $"MatId_{Id}";
}

public enum MaterialPassType : uint
{
    Opaque = 0,
    AlphaMask,
    Transparent,
    WBOIT,
    Wireframe,
    Count,
}

/// <summary>
/// Base abstraction for all materials used by the rendering engine.
/// Concrete material types should inherit from <see cref="Material{TProperties}"/> to expose typed properties.
/// </summary>
public class PBRMaterial : IDisposable
{
    public MaterialTypeId MaterialId { get; }
    public string Name { get; } = string.Empty;

    private bool _initialized = false;
    private bool _disposedValue;

    /// <summary>
    /// Gets the render pipeline resource set.
    /// </summary>
    public RenderPipelineResource[] Pipelines { get; } =
    [.. Enumerable.Repeat(RenderPipelineResource.Null, (int)MaterialPassType.Count)];

    public virtual ulong CustomBufferAddress { get; } = 0;

    public PBRMaterial(string name)
    {
        Name = name;
        MaterialId =
            PBRMaterialTypeRegistry.GetTypeId(name)
            ?? throw new ArgumentException(name + " is not a registered material type.");
        for (var i = 0; i < Pipelines.Length; i++)
        {
            Pipelines[i] = RenderPipelineResource.Null;
        }
    }

    public PBRMaterial()
    {
        MaterialId = 0; // Invalid material type
    }

    internal bool Initialize(IContext context, IList<RenderPipelineDesc> pipelineDesc)
    {
        if (_initialized)
        {
            return true;
        }
        if (OnCreate(context, pipelineDesc))
        {
            _initialized = true;
            return true;
        }
        return false;
    }

    /// <summary>
    /// Replaces the pipelines after a shader has changed.
    /// </summary>
    internal bool ReloadPipelines(IContext context, IList<RenderPipelineDesc> pipelineDescSets)
    {
        return !_initialized || OnReloadPipelines(context, pipelineDescSets);
    }

    protected virtual bool OnCreate(IContext context, IList<RenderPipelineDesc> pipelineDescSets)
    {
        return CreatePipelines(context, pipelineDescSets);
    }

    /// <summary>
    /// Called instead of <see cref="OnCreate"/> when the pipelines are rebuilt from changed shaders.
    /// Override it if <see cref="OnCreate"/> modifies the pipeline descriptions.
    /// </summary>
    protected virtual bool OnReloadPipelines(
        IContext context,
        IList<RenderPipelineDesc> pipelineDescSets
    )
    {
        return CreatePipelines(context, pipelineDescSets);
    }

    private bool CreatePipelines(IContext context, IList<RenderPipelineDesc> pipelineDescSets)
    {
        for (var i = 0; i < pipelineDescSets.Count; i++)
        {
            pipelineDescSets[i].WriteSpecInfo(0, MaterialId);
            // Create the pipeline
            Disposer.Replace(ref Pipelines[i], context.CreateRenderPipeline(pipelineDescSets[i]));
        }

        return Pipelines.Take(pipelineDescSets.Count).All(pipeline => pipeline.Valid);
    }

    public bool Bind(
        ICommandBuffer cmdBuf,
        MaterialPassType passType,
        ReadOnlySpan<bool> colorWrites = default
    )
    {
        return OnBind(cmdBuf, passType, colorWrites);
    }

    protected virtual bool OnBind(
        ICommandBuffer cmdBuf,
        MaterialPassType passType,
        ReadOnlySpan<bool> colorWrites
    )
    {
        var pipeline = Pipelines[(int)passType];
        if (!pipeline.Valid)
        {
            return false;
        }
        cmdBuf.BindRenderPipeline(pipeline, colorWrites);
        return true;
    }

    protected virtual void OnEndRender() { }

    /// <summary>
    /// Optional friendly name useful for debugging or UI.
    /// Delegates to the underlying properties debug name when available.
    /// </summary>
    public virtual string? DebugName => null;

    protected virtual void OnDisposing() { }

    private void Dispose(bool disposing)
    {
        if (!_disposedValue)
        {
            if (disposing)
            {
                _initialized = false;
                OnDisposing();
                foreach (var pipeline in Pipelines)
                    pipeline.Dispose();
            }

            // TODO: free unmanaged resources (unmanaged objects) and override finalizer
            // TODO: set large fields to null
            _disposedValue = true;
        }
    }

    // // TODO: override finalizer only if 'Dispose(bool disposing)' has code to free unmanaged resources
    // ~Material()
    // {
    //     // Do not change this code. Put cleanup code in 'Dispose(bool disposing)' method
    //     Dispose(disposing: false);
    // }

    public void Dispose()
    {
        // Do not change this code. Put cleanup code in 'Dispose(bool disposing)' method
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }
}
