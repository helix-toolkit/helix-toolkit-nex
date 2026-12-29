using System.Collections.Concurrent;

namespace HelixToolkit.Nex.Material;

public class PBRMaterialManager(
    IContext context,
    IPBRMaterialPropertyManager propertyManager,
    RenderTargetFormats? formats = null
)
    : IPBRMaterialManager,
        IShaderReloadable
{
    private static readonly ILogger _logger = LogManager.Create<PBRMaterialManager>();

    private readonly ConcurrentDictionary<MaterialTypeId, PBRMaterial> _materials = new();
    private readonly ConcurrentDictionary<string, MaterialTypeId> _nameToId = new();
    private readonly MaterialShaderResult?[] _uberShaderResults = new MaterialShaderResult?[
        (int)MaterialPassType.Count
    ];
    private readonly ShaderDependencyTracker _shaderDependencies = new();
    private readonly RenderTargetFormats _formats = formats ?? new();

    public IContext Context { get; } = context;

    public IPBRMaterialPropertyManager MaterialPropertyManager { get; } = propertyManager;

    public int Count => _materials.Count;

    private IList<RenderPipelineDesc> CreateDefaultUberPipelineDesc(string? debugName)
    {
        var descSets = new RenderPipelineDesc[(int)MaterialPassType.Count];

        {
            var idx = (int)MaterialPassType.Opaque;
            _uberShaderResults[idx] ??= new PBRMaterialShaderBuilder()
                .WithForwardPlus(true)
                .WithUberShader()
                .WithDefine(BuildFlags.OUTPUT_DRAW_ID)
                .BuildMaterialPipeline(Context, $"Uber_{MaterialPassType.Opaque}");
            var desc = new RenderPipelineDesc
            {
                VertexShader = _uberShaderResults[idx]!.VertexShader,
                FragmentShader = _uberShaderResults[idx]!.FragmentShader,
                Topology = Topology.Triangle,
                CullMode = CullMode.Back,
                DepthFormat = _formats.DepthFormat,
                PolygonMode = PolygonMode.Fill,
                DebugName = debugName ?? string.Empty,
            };
            desc.Colors[0] = ColorAttachment.CreateOpaque(
                GraphicsSettings.IntermediateTargetFormat
            );
            desc.Colors[1] = new ColorAttachment()
            {
                Format = GraphicsSettings.MeshIdTexFormat,
                BlendEnabled = false,
            };
            descSets[(int)MaterialPassType.Opaque] = desc;
        }
        {
            var idx = (int)MaterialPassType.AlphaMask;
            _uberShaderResults[idx] ??= new PBRMaterialShaderBuilder()
                .WithForwardPlus(true)
                .WithUberShader()
                .WithDefine(BuildFlags.OUTPUT_DRAW_ID)
                .WithDefine(BuildFlags.ALPHA_MASK)
                .BuildMaterialPipeline(Context, $"Uber_{MaterialPassType.AlphaMask}");
            var desc = new RenderPipelineDesc
            {
                VertexShader = _uberShaderResults[idx]!.VertexShader,
                FragmentShader = _uberShaderResults[idx]!.FragmentShader,
                Topology = Topology.Triangle,
                CullMode = CullMode.None,
                DepthFormat = _formats.DepthFormat,
                PolygonMode = PolygonMode.Fill,
                DebugName = debugName ?? string.Empty,
            };
            desc.Colors[0] = ColorAttachment.CreateOpaque(
                GraphicsSettings.IntermediateTargetFormat
            );
            desc.Colors[1] = new ColorAttachment()
            {
                Format = GraphicsSettings.MeshIdTexFormat,
                BlendEnabled = false,
            };
            descSets[(int)MaterialPassType.AlphaMask] = desc;
        }
        {
            var idx = (int)MaterialPassType.Transparent;
            _uberShaderResults[idx] ??= new PBRMaterialShaderBuilder()
                .WithForwardPlus(true)
                .WithUberShader()
                .WithDefine(BuildFlags.OUTPUT_DRAW_ID)
                .WithDefine(BuildFlags.FP_USE_TRANSPARENT_LIGHT_LIST)
                .BuildMaterialPipeline(Context, $"Uber_{MaterialPassType.Transparent}");
            var desc = new RenderPipelineDesc
            {
                VertexShader = _uberShaderResults[idx]!.VertexShader,
                FragmentShader = _uberShaderResults[idx]!.FragmentShader,
                Topology = Topology.Triangle,
                CullMode = CullMode.None,
                DepthFormat = _formats.DepthFormat,
                PolygonMode = PolygonMode.Fill,
                DebugName = debugName ?? string.Empty,
            };
            desc.Colors[0] = ColorAttachment.CreateAlphaBlend(
                GraphicsSettings.IntermediateTargetFormat
            );
            desc.Colors[1] = new ColorAttachment()
            {
                Format = GraphicsSettings.MeshIdTexFormat,
                BlendEnabled = false,
            };
            descSets[(int)MaterialPassType.Transparent] = desc;
        }
        {
            var idx = (int)MaterialPassType.WBOIT;
            _uberShaderResults[idx] ??= new PBRMaterialShaderBuilder()
                .WithForwardPlus(true)
                .WithUberShader()
                .WithDefine(BuildFlags.OUTPUT_DRAW_ID)
                .WithDefine(BuildFlags.TRANSPARENT_PASS)
                .BuildMaterialPipeline(Context, $"Uber_{MaterialPassType.WBOIT}");
            var desc = new RenderPipelineDesc
            {
                VertexShader = _uberShaderResults[idx]!.VertexShader,
                FragmentShader = _uberShaderResults[idx]!.FragmentShader,
                Topology = Topology.Triangle,
                CullMode = CullMode.None,
                DepthFormat = _formats.DepthFormat,
                PolygonMode = PolygonMode.Fill,
                DebugName = debugName ?? string.Empty,
            };

            // The WBOIT fragment shader writes only the accumulation/revealage targets (and the
            // mesh id), never outColor. Mask attachment 0 so the opaque scene color is left intact
            // instead of receiving undefined values.
            desc.Colors[0] = new ColorAttachment()
            {
                Format = GraphicsSettings.IntermediateTargetFormat,
                BlendEnabled = false,
                WriteMask = ColorWriteMask.None,
            };

            desc.Colors[1] = new ColorAttachment()
            {
                Format = GraphicsSettings.MeshIdTexFormat,
                BlendEnabled = false,
            };

            // WBOIT accumulation (RGBA16F): additive blend (ONE / ONE).
            // Each fragment writes vec4(color.rgb * alpha * w, alpha * w) and all
            // contributions are summed together.
            desc.Colors[2] = ColorAttachment.CreateWboitAccumulation(
                GraphicsSettings.IntermediateTargetFormat
            );
            // WBOIT revealage (R16F): multiplicative blend (ZERO / ONE_MINUS_SRC_COLOR).
            // Buffer is cleared to 1.0; each fragment outputs alpha, and the hardware
            // computes dst = dst * (1 - alpha), yielding the product of all (1 - alpha_i).
            desc.Colors[3] = ColorAttachment.CreateWboitRevealage(Format.R_F16);
            descSets[(int)MaterialPassType.WBOIT] = desc;
        }
        {
            var idx = (int)MaterialPassType.Wireframe;
            _uberShaderResults[idx] ??= new PBRMaterialShaderBuilder()
                .WithForwardPlus(false)
                .WithUberShader(false)
                .WithDefine("WIREFRAME_PASS")
                .WithDefine("EXCLUDE_MESH_PROPS")
                .BuildMaterialPipeline(Context, $"Uber_{MaterialPassType.Wireframe}");
            var desc = new RenderPipelineDesc
            {
                VertexShader = _uberShaderResults[idx]!.VertexShader,
                FragmentShader = _uberShaderResults[idx]!.FragmentShader,
                Topology = Topology.Triangle,
                CullMode = CullMode.None,
                DepthFormat = _formats.DepthFormat,
                PolygonMode = PolygonMode.Line,
                DebugName = debugName ?? string.Empty,
            };
            desc.Colors[0] = ColorAttachment.CreateAlphaBlend(
                GraphicsSettings.IntermediateTargetFormat
            );

            desc.Colors[1] = new ColorAttachment()
            {
                Format = GraphicsSettings.MeshIdTexFormat,
                BlendEnabled = false,
            };
            descSets[(int)MaterialPassType.Wireframe] = desc;
        }
        return descSets;
    }

    public MaterialPropertyCreator CreateMaterial(
        string name,
        Func<string, PBRMaterial> builderFunc
    )
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNullOrEmpty(name);
        var material = builderFunc(name);

        if (!material.Initialize(
                Context,
                _shaderDependencies.Track(() => CreateDefaultUberPipelineDesc(name))
            ))
        {
            throw new InvalidOperationException("Failed to create material pipeline");
        }
        if (!_materials.TryAdd(material.MaterialId, material))
        {
            material.Dispose();
            throw new InvalidOperationException("Failed to add material to repository");
        }
        _nameToId.TryAdd(name, material.MaterialId);
        return new MaterialPropertyCreator(name, MaterialPropertyManager);
    }

    /// <inheritdoc />
    public ShaderReloadResult ReloadShaders(IReadOnlySet<string> changedFiles)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _shaderDependencies.Reload(nameof(PBRMaterialManager), changedFiles, RebuildPipelines);
    }

    private bool RebuildPipelines()
    {
        var previous = _uberShaderResults.ToArray();
        Array.Clear(_uberShaderResults);
        var compiled = false;
        try
        {
            CreateDefaultUberPipelineDesc(null);
            foreach (var result in _uberShaderResults)
            {
                if (result is { Success: false })
                {
                    _logger.LogError(
                        "Failed to rebuild the PBR shaders: {ERRORS}",
                        string.Join("\n", result.Errors)
                    );
                    return false;
                }
            }
            compiled = true;
        }
        finally
        {
            // Keep the set that compiled, and dispose the other one
            var unused = compiled ? previous : _uberShaderResults.ToArray();
            if (!compiled)
            {
                previous.CopyTo(_uberShaderResults, 0);
            }
            foreach (var result in unused)
            {
                result?.Dispose();
            }
        }

        var succeeded = true;
        foreach (var material in _materials.Values)
        {
            succeeded &= material.ReloadPipelines(
                Context,
                CreateDefaultUberPipelineDesc(material.Name)
            );
        }
        return succeeded;
    }

    public int CreatePBRMaterialsFromRegistry()
    {
        foreach (var material in PBRMaterialTypeRegistry.GetAllRegistrations())
        {
            CreateMaterial(material.Name, material.BuilderFunction);
        }
        return PBRMaterialTypeRegistry.GetAllRegistrations().Count;
    }

    public void DestroyMaterial(MaterialTypeId id)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_materials.TryRemove(id, out var material))
        {
            _nameToId.TryRemove(material.Name, out _);
            material.Dispose();
        }
    }

    public bool TryGetMaterialByName(string name, out PBRMaterial? material)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_nameToId.TryGetValue(name, out var id))
        {
            return _materials.TryGetValue(id, out material);
        }
        material = null;
        return false;
    }

    public RenderPipelineHandle GetMaterialPipeline(
        MaterialTypeId materialType,
        MaterialPassType type
    )
    {
        return _materials.TryGetValue(materialType, out var material)
            ? material.Pipelines[(int)type]
            : RenderPipelineHandle.Null;
    }

    public PBRMaterial? GetMaterial(MaterialTypeId materialType)
    {
        return _materials.TryGetValue(materialType, out var material) ? material : null;
    }

    public void Clear()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        foreach (var material in _materials.Values)
        {
            material.Dispose();
        }
        _materials.Clear();
    }

    #region IDisposable Support

    private bool _disposed;

    private void Dispose(bool disposing)
    {
        if (!_disposed)
        {
            if (disposing)
            {
                Clear();
                for (var i = 0; i < _uberShaderResults.Length; i++)
                    _uberShaderResults[i]?.Dispose();
            }

            // TODO: free unmanaged resources (unmanaged objects) and override finalizer
            // TODO: set large fields to null
            _disposed = true;
        }
    }

    // // TODO: override finalizer only if 'Dispose(bool disposing)' has code to free unmanaged resources
    // ~MaterialManager()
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
    #endregion
}
