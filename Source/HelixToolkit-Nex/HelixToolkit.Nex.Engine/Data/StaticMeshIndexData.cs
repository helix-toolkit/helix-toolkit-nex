namespace HelixToolkit.Nex.Engine.Data;

public sealed class StaticMeshIndexData : Initializable, IStaticMeshIndexData
{
    public const int InitialBufferSize = 1024 * 10;
    private static readonly ITracer _tracer = TracerFactory.GetTracer(nameof(StaticMeshIndexData));
    private static readonly ILogger _logger = LogManager.Create(nameof(StaticMeshIndexData));

    private readonly IContext _context;
    private readonly ResourceManager _resourceManager;

    private ElementBuffer<uint>? _buffer;

    // The version of the indices in the buffer, null before the first upload
    private ulong? _version;

    public BufferHandle Buffer => _buffer is null ? BufferHandle.Null : _buffer.Buffer;

    public uint Stride { get; } = sizeof(uint);

    public uint Count => _buffer is null ? 0 : (uint)_buffer.Count;
    public ulong GpuAddress => _buffer is null ? 0 : _buffer.Buffer.GpuAddress;

    public ulong LayoutVersion { get; private set; }

    public override string Name => nameof(StaticMeshIndexData);

    public StaticMeshIndexData(ResourceManager resourceManager)
    {
        _context = resourceManager.Context;
        _resourceManager = resourceManager;
    }

    protected override ResultCode OnInitializing()
    {
        _buffer = CreateBuffer(InitialBufferSize);
        return ResultCode.Ok;
    }

    private ElementBuffer<uint> CreateBuffer(int capacity)
    {
        return new ElementBuffer<uint>(
            _context,
            capacity,
            BufferUsageBits.Storage | BufferUsageBits.Index,
            true,
            "StaticMeshIndices"
        );
    }

    protected override ResultCode OnTearingDown()
    {
        _buffer?.Dispose();
        _buffer = null;
        _version = null;
        return ResultCode.Ok;
    }

    public bool Update()
    {
        if (_buffer is null)
        {
            return false;
        }
        var version = _resourceManager.Geometries.StaticIndexVersion;
        if (version == _version)
        {
            return true;
        }
        using var t = _tracer.BeginScope(nameof(Update));
        _logger.LogInformation("Updating static mesh index buffer...");
        // A new buffer, since viewports that are recorded or submitted already still draw with the former indices.
        // The context frees the former buffer once the GPU has finished with it.
        var capacity = Math.Max(InitialBufferSize, _resourceManager.Geometries.TotalStaticIndexCount);
        var buffer = CreateBuffer(capacity);
        var result = buffer.Buffer.Valid
            ? _resourceManager.Geometries.UploadStaticMeshIndices(buffer)
            : ResultCode.OutOfMemory;
        if (result != ResultCode.Ok)
        {
            _logger.LogError("Failed to update the static mesh indices: {RESULT}", result);
            buffer.Dispose();
            // The former indices, if any, are still right for the existing draws. Try again in the next frame
            return Buffer.Valid;
        }
        _buffer.Dispose();
        _buffer = buffer;
        ++LayoutVersion;
        _version = version;
        return true;
    }
}
