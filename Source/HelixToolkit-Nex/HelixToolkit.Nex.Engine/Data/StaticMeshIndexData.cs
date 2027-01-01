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
        _buffer = new ElementBuffer<uint>(
            _context,
            InitialBufferSize,
            BufferUsageBits.Storage | BufferUsageBits.Index,
            true,
            "StaticMeshIndices"
        );
        return ResultCode.Ok;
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
        if (!Buffer.Valid || _buffer is null)
        {
            return false;
        }
        var version = _resourceManager.Geometries.StaticIndexVersion;
        if (version == _version)
        {
            return true;
        }
        using var t = _tracer.BeginScope(nameof(Update));
        // Make sure GPU is not using the buffer before updating.
        // Must not reset the fence here, engine will handle it.
        _context.WaitAll(false);
        _logger.LogInformation("Updating static mesh index buffer...");
        var result = _resourceManager.Geometries.UploadStaticMeshIndices(_buffer);
        // The offsets may have moved even when the upload failed halfway.
        ++LayoutVersion;
        if (result == ResultCode.Ok)
        {
            _version = version;
        }
        return true;
    }
}
