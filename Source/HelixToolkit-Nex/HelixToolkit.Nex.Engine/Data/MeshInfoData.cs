namespace HelixToolkit.Nex.Engine.Data;

internal sealed class MeshInfoData : Initializable, IRenderData
{
    public const int InitialBufferSize = 64;
    private static readonly ITracer _tracer = TracerFactory.GetTracer(nameof(MeshInfoData));
    private readonly IResourceManager _resourceManager;

    // A ring, so that an update does not have to wait for the frames that the GPU still draws
    private RingElementBuffer<MeshInfo>? _buffer;
    private readonly HashSet<Geometry> _changed = [];

    // The version of the geometries in the buffer, null before the first upload
    private ulong? _version;

    public IContext Context => _resourceManager.Context;

    public BufferHandle Buffer => _buffer is null ? BufferHandle.Null : _buffer.Buffer;

    public uint Stride { get; } = MeshInfo.SizeInBytes;

    public uint Count => _buffer is null ? 0 : (uint)_buffer.Count;
    public ulong GpuAddress => _buffer is null ? 0 : _buffer.Buffer.GpuAddress;

    public override string Name { get; } = nameof(MeshInfoData);

    public MeshInfoData(IResourceManager resourceManager)
    {
        _resourceManager = resourceManager;
    }

    public bool Update()
    {
        if (_buffer is null)
        {
            return false;
        }
        // Read before uploading, so that bounds changed meanwhile by another thread trigger another update
        var version = _resourceManager.Geometries.ChangeVersion;
        if (version == _version)
        {
            return true;
        }
        using var t = _tracer.BeginScope(nameof(Update));
        if (_buffer.CurrentVersion != 0) // Otherwise nothing was drawn with the slot
        {
            _buffer.Advance();
        }
        if (
            TryUpdateChanged(_buffer)
            || _resourceManager.Geometries.UploadMeshInfoDynamic(_buffer.Current).CheckResult() == ResultCode.Ok
        )
        {
            _version = version;
            _buffer.CurrentVersion = version + 1; // 0 is a slot without data
        }
        else
        {
            _version = null; // Try again in the next frame
            _buffer.CurrentVersion = 0;
        }
        _changed.Clear(); // Do not keep removed geometries alive
        return _version is not null;
    }

    /// <summary>
    /// Writes only the geometries that have changed since the current slot was written.
    /// </summary>
    /// <returns><see langword="false"/> if all geometries have to be written.</returns>
    private bool TryUpdateChanged(RingElementBuffer<MeshInfo> buffer)
    {
        if (
            buffer.CurrentVersion == 0
            || !_resourceManager.Geometries.TryGetChanges(buffer.CurrentVersion - 1, _changed)
        )
        {
            return false;
        }
        foreach (var geometry in _changed)
        {
            // The geometry may have been removed, and may even belong to another manager now
            var id = geometry.Id;
            if (id >= buffer.Count || _resourceManager.Geometries.GetGeometryById(id) != geometry)
            {
                return false;
            }
            var info = geometry.GetMeshInfo();
            if (buffer.WriteElement(ref info, (int)id) != ResultCode.Ok)
            {
                return false;
            }
        }
        return true;
    }

    protected override ResultCode OnInitializing()
    {
        _buffer = new RingElementBuffer<MeshInfo>(
            Context,
            (int)GraphicsSettings.MaxFrameInFlight,
            InitialBufferSize,
            BufferUsageBits.Storage,
            true,
            "MeshInfo"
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
}
