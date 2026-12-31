using HelixToolkit.Nex.Engine.Components;

namespace HelixToolkit.Nex.Engine.Data;

internal class DirectionalLightData : Initializable, IDirectionalLightData
{
    private DirectionalLights _lights = new() { LightCount = 0 };

    private static readonly ILogger _logger = LogManager.Create<DirectionalLightData>();

    private long _lastBufferUpdateTicks = 0;
    private long _lastDataUpdateTicks = Stopwatch.GetTimestamp();
    private EntityCollection? _entities;

    public World World { get; }

    public IContext Context { get; }

    private RingFixSizeBuffer<DirectionalLights>? _buffer;
    public BufferHandle Buffer => _buffer?.Current ?? BufferHandle.Null;

    public uint Stride { get; } = DirectionalLights.SizeInBytes;

    public uint Count { private set; get; } = 0;

    /// <inheritdoc/>
    public DirectionalLights Lights => _lights;

    public ulong GpuAddress => _buffer is null ? 0 : _buffer.GpuAddress;

    public override string Name { get; }

    public DirectionalLightData(IContext context, World world)
    {
        Context = context;
        World = world;
        Name = $"{nameof(DirectionalLightData)}_{World.Id}";
    }

    protected override ResultCode OnInitializing()
    {
        _entities = World
            .CreateCollection()
            .Has<DirectionalLightInfo>()
            .Has<WorldTransform>()
            .Build();
        _entities.EntityChanged += OnLightChanged;
        _entities.EntityAdded += OnLightChanged;
        _entities.EntityRemoved += OnLightChanged;
        _buffer = new(
            Context,
            (int)GraphicsSettings.MaxFrameInFlight,
            BufferUsageBits.Storage,
            debugName: $"DirLight"
        );
        return ResultCode.Ok;
    }

    protected override ResultCode OnTearingDown()
    {
        Disposer.DisposeAndRemove(ref _buffer);
        Disposer.DisposeAndRemove(ref _entities);
        return ResultCode.Ok;
    }

    public bool Update()
    {
        if (_buffer is null)
        {
            return false;
        }
        if (_lastDataUpdateTicks <= _lastBufferUpdateTicks)
        {
            return true;
        }
        if (_entities is null)
        {
            return false;
        }
        var lights = new DirectionalLights { LightCount = 0 };
        foreach (var entity in _entities)
        {
            ref var lightComp = ref entity.Get<DirectionalLightInfo>();
            ref var transform = ref entity.Get<WorldTransform>();
            var light = lightComp.Light;
            light.Direction = Vector3.TransformNormal(light.Direction, transform.Value);
            lights.SetLights((int)lights.LightCount++, light);
            if (lights.LightCount >= DirectionalLights.MaxLightsCount)
            {
                break;
            }
        }
        Count = lights.LightCount;
        _lights = lights;
        _buffer.AdvanceAndUpdate(ref lights);
        _lastBufferUpdateTicks = _lastDataUpdateTicks;
        return true;
    }

    private void OnLightChanged(object? source, Entity entity)
    {
        _lastDataUpdateTicks = Stopwatch.GetTimestamp();
    }

    private void OnLightChanged(object? source, EntityChangedEvent msg)
    {
        _lastDataUpdateTicks = Stopwatch.GetTimestamp();
    }
}
