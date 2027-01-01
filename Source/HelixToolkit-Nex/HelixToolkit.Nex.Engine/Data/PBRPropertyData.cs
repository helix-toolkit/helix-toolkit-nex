namespace HelixToolkit.Nex.Engine.Data;

public sealed class PBRPropertyData : Initializable, IPBRPropertyData
{
    public const int InitialBufferSize = 64;
    private static readonly ILogger _logger = LogManager.Create<PBRPropertyData>();
    private static readonly ITracer _tracer = TracerFactory.GetTracer(nameof(PBRPropertyData));
    private readonly IContext _context;
    private readonly ResourceManager _resourceManager;

    private ElementBuffer<PBRProperties>? _buffer;

    private long _lastBufferUpdateTicks = 0;
    private long _lastDataUpdateTicks = Stopwatch.GetTimestamp();
    private IEventSubscription? _sub;

    // Guards the pending changes: any thread may dispatch the events.
    private readonly object _pendingLock = new();
    private HashSet<uint> _updatedProps = [];
    private HashSet<uint> _uploadingProps = [];
    private bool _needFullUpdate = true;

    public BufferHandle Buffer => _buffer is null ? BufferHandle.Null : _buffer.Buffer;

    public uint Stride { get; } = PBRProperties.SizeInBytes;

    public uint Count => _buffer is null ? 0 : (uint)_buffer.Count;

    public ulong GpuAddress => _buffer is null ? 0 : _buffer.Buffer.GpuAddress;

    public override string Name { get; } = nameof(PBRPropertyData);

    public PBRPropertyData(ResourceManager resourceManager)
    {
        _context = resourceManager.Context;
        _resourceManager = resourceManager;
    }

    protected override ResultCode OnInitializing()
    {
        _buffer = new ElementBuffer<PBRProperties>(
            _context,
            InitialBufferSize,
            BufferUsageBits.Storage,
            true,
            "PBRProperties"
        );
        _sub = _resourceManager.PBRPropertyManager.Events.Subscribe<MaterialPropsUpdatedEvent>(
            (e) =>
            {
                _logger.LogTrace(
                    "Material Props is changed. Index: {INDEX}; Op: {OP};",
                    e.Index,
                    e.Operation
                );
                lock (_pendingLock)
                {
                    _lastDataUpdateTicks = Stopwatch.GetTimestamp();
                    if (e.Operation == MaterialPropertyOp.Create)
                    {
                        _needFullUpdate = true;
                    }
                    if (!_needFullUpdate)
                    {
                        if (
                            e.Operation == MaterialPropertyOp.Update
                            || e.Operation == MaterialPropertyOp.TypeChange
                        )
                        {
                            _updatedProps.Add(e.Index);
                        }
                    }
                }
            }
        );
        return ResultCode.Ok;
    }

    protected override ResultCode OnTearingDown()
    {
        Disposer.DisposeAndRemove(ref _sub);
        Disposer.DisposeAndRemove(ref _buffer);
        return ResultCode.Ok;
    }

    public bool Update()
    {
        // The buffer is missing if it could not be created or could not grow before
        if (_buffer is null || _buffer.EnsureCapacity(InitialBufferSize, exact: true) != ResultCode.Ok)
        {
            return false;
        }
        if (_lastDataUpdateTicks <= _lastBufferUpdateTicks)
        {
            return true;
        }
        using var t = _tracer.BeginScope(nameof(Update));
        // Make sure GPU is not using the buffer before updating.
        // Must not reset the fence here, engine will handle it.
        _context.WaitAll(reset: false);

        // Take the pending changes; events arriving during the upload are kept for the next one.
        bool fullUpdate;
        long dataUpdateTicks;
        lock (_pendingLock)
        {
            fullUpdate = _needFullUpdate;
            dataUpdateTicks = _lastDataUpdateTicks;
            _needFullUpdate = false;
            (_updatedProps, _uploadingProps) = (_uploadingProps, _updatedProps);
        }

        var uploaded = false;
        try
        {
            var mgr = _resourceManager.PBRPropertyManager;
            uploaded = fullUpdate
                ? mgr.UploadDynamic(_buffer).CheckResult() == ResultCode.Ok
                : mgr.UploadDynamic(_buffer, _uploadingProps) == ResultCode.Ok;
        }
        finally
        {
            _uploadingProps.Clear();
            if (uploaded)
            {
                _lastBufferUpdateTicks = dataUpdateTicks;
            }
            else
            {
                // The buffer content is unknown: the next update uploads everything.
                lock (_pendingLock)
                {
                    _needFullUpdate = true;
                }
            }
        }
        return Buffer.Valid; // A failed growth leaves no buffer to draw with
    }
}
