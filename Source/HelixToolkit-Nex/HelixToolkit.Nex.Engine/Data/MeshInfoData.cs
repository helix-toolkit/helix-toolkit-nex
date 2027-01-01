namespace HelixToolkit.Nex.Engine.Data;

internal sealed class MeshInfoData : Initializable, IRenderData
{
    public const int InitialBufferSize = 64;
    private static readonly ITracer _tracer = TracerFactory.GetTracer(nameof(MeshInfoData));
    private readonly IResourceManager _resourceManager;
    private ElementBuffer<MeshInfo>? _buffer;

    // The version of the geometries in the buffer, null before the first upload
    private ulong? _contentVersion;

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
        if (!Buffer.Valid || _buffer is null)
        {
            return false;
        }
        // Not the GeometryUpdatedEvent, which arrives in the next frame: the draws use the new size of a
        // geometry in this one. Read before uploading, so a change made meanwhile triggers another update.
        var contentVersion = _resourceManager.Geometries.ContentVersion;
        if (contentVersion == _contentVersion)
        {
            return true;
        }
        using var t = _tracer.BeginScope(nameof(Update));
        // Make sure GPU is not using the buffer before updating.
        // Must not reset the fence here, engine will handle it.
        Context.WaitAll(reset: false);
        if (_resourceManager.Geometries.UploadMeshInfoDynamic(_buffer).CheckResult() == ResultCode.Ok)
        {
            _contentVersion = contentVersion;
        }
        return true;
    }

    protected override ResultCode OnInitializing()
    {
        _buffer = new ElementBuffer<MeshInfo>(
            Context,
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
        _contentVersion = null;
        return ResultCode.Ok;
    }
}
