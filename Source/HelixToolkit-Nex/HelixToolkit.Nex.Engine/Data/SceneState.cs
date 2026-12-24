using HelixToolkit.Nex.ECS.Events;

namespace HelixToolkit.Nex.Engine.Data;

public sealed class SceneState : Initializable, IRenderData
{
    private static readonly ITracer _tracer = TracerFactory.GetTracer(nameof(SceneState));
    private readonly IContext _context;
    private readonly IComponents<Renderable> _renderables;
    private readonly IComponents<NodeInfo> _nodeInfos;
    private readonly IComponents<WorldTransform> _worldTransforms;
    public World World { get; }

    private RingElementBuffer<GpuNodeInfo>? _buffer;
    private readonly FastList<Subscription> _subscriptions = [];

    // CPU copy of the node infos, indexed by Renderable.GPUIndex, and the content version that last
    // changed each one (see RingElementBuffer.CurrentVersion). A ring slot older than the last full
    // upload is re-uploaded whole; otherwise only the nodes changed after its version are patched.
    private readonly FastList<GpuNodeInfo> _nodes = [];
    private readonly FastList<ulong> _nodeVersions = [];
    private ulong _version;
    private ulong _fullUploadVersion;

    public override string Name => nameof(SceneState);

    public bool NodeInfoDirty { private set; get; } = true;

    public bool SceneGraphDirty { private set; get; } = true;

    public bool TransformUpdated { private set; get; } = true;

    public BufferHandle Buffer => _buffer?.Buffer ?? BufferHandle.Null;

    public ulong GpuAddress => _buffer?.Buffer?.GpuAddress ?? 0;

    public uint Stride => NativeHelper.SizeOf<GpuNodeInfo>();

    public uint Count => (uint)(_buffer?.Count ?? 0);

    public SceneState(IContext context, World world)
    {
        _context = context;
        World = world;
        _renderables = World.GetComponents<Renderable>();
        _worldTransforms = World.GetComponents<WorldTransform>();
        _nodeInfos = World.GetComponents<NodeInfo>();
    }

    protected override ResultCode OnInitializing()
    {
        _buffer = new RingElementBuffer<GpuNodeInfo>(
            _context,
            (int)GraphicsSettings.MaxFrameInFlight,
            1024
        );
        _subscriptions.Add(World.Register<ComponentChangedEvent<Transform>>(OnTransformChanged));
        _subscriptions.Add(
            World.Register<ComponentChangedEvent<WorldTransform>>(OnWorldTransformChanged)
        );
        _subscriptions.Add(World.Register<ComponentChangedEvent<Parent>>(OnParentChanged));
        _subscriptions.Add(World.Register<ComponentChangedEvent<Renderable>>(OnRenderableChanged));
        _subscriptions.Add(World.Register<ComponentChangedEvent<NodeInfo>>(OnNodeInfoChanged));
        return ResultCode.Ok;
    }

    protected override ResultCode OnTearingDown()
    {
        foreach (var subscription in _subscriptions)
        {
            subscription.Dispose();
        }
        _subscriptions.Clear();
        Disposer.DisposeAndRemove(ref _buffer);
        _nodes.Clear();
        _nodeVersions.Clear();
        return ResultCode.Ok;
    }

    private void OnTransformChanged(World _, ComponentChangedEvent<Transform> e)
    {
        NodeInfoDirty = true;
    }

    private void OnWorldTransformChanged(World _, ComponentChangedEvent<WorldTransform> e)
    {
        var entity = e.Entity;
        if (entity.Has<Renderable>())
        {
            // Flags the node for the next partial update.
            _renderables[entity].UpdateCounter = 1;
            TransformUpdated = true;
        }
    }

    private void OnParentChanged(World _, ComponentChangedEvent<Parent> e)
    {
        SceneGraphDirty = true;
    }

    private void OnRenderableChanged(World _, ComponentChangedEvent<Renderable> e)
    {
        SceneGraphDirty = true;
    }

    private void OnNodeInfoChanged(World _, ComponentChangedEvent<NodeInfo> e)
    {
        var entity = e.Entity;
        if (entity.Has<Renderable>())
        {
            _renderables[entity].UpdateCounter = 1;
            NodeInfoDirty = true;
        }
    }

    public bool Update()
    {
        if (SceneGraphDirty)
        {
            using var scope = _tracer.BeginScope("SortSceneNodes");
            World.SortSceneNodes();
            NodeInfoDirty = true;
        }
        if (NodeInfoDirty)
        {
            using var scope = _tracer.BeginScope("UpdateTransforms");
            World.UpdateTransforms();
        }

        if (SceneGraphDirty)
        {
            FullUpload();
        }
        else if (NodeInfoDirty || TransformUpdated)
        {
            PartialUpdate();
        }
        SceneGraphDirty = false;
        NodeInfoDirty = false;
        TransformUpdated = false;
        return true;
    }

    private GpuNodeInfo CreateNodeInfo(Entity entity, ref Renderable renderable)
    {
        return new GpuNodeInfo
        {
            Enabled = _nodeInfos[entity].Enabled ? 1u : 0u,
            WorldId = (uint)entity.WorldId,
            EntityId = (uint)entity.Id,
            Transform = _worldTransforms[entity].Value,
            RenderMask = renderable.RenderMask,
        };
    }

    private void FullUpload()
    {
        _fullUploadVersion = ++_version;
        _nodes.Clear();
        _nodeVersions.Clear();
        foreach (var entity in _renderables.GetEntities())
        {
            ref var renderable = ref _renderables[entity];
            renderable.GPUIndex = _nodes.Count;
            renderable.UpdateCounter = 0;
            _nodes.Add(CreateNodeInfo(entity, ref renderable));
            _nodeVersions.Add(_fullUploadVersion);
        }
        // Earlier slots keep the old layout for the submits in flight that read them; each slot is
        // re-uploaded whole the next time the ring reaches it.
        UploadToGpu();

        World.Send(new SceneChangedEvents());
    }

    private void PartialUpdate()
    {
        var version = _version + 1;
        var changed = false;
        foreach (var entity in _renderables.GetEntities())
        {
            ref var renderable = ref _renderables[entity];
            if (renderable.UpdateCounter > 0)
            {
                renderable.UpdateCounter = 0;
                var index = renderable.GPUIndex;
                Debug.Assert(index >= 0 && index < _nodes.Count);
                if (index < 0 || index >= _nodes.Count)
                {
                    continue;
                }
                _nodes[index] = CreateNodeInfo(entity, ref renderable);
                _nodeVersions[index] = version;
                changed = true;
            }
        }
        if (changed)
        {
            _version = version;
            UploadToGpu();
        }
    }

    /// <summary>
    /// Advances the ring, never onto a slot that submits in flight may still read, and brings the new
    /// slot up to date with <see cref="_nodes"/>.
    /// </summary>
    private void UploadToGpu()
    {
        if (_buffer is null)
        {
            return;
        }
        _buffer.Advance();
        if (_buffer.CurrentVersion < _fullUploadVersion)
        {
            _buffer.Upload(_nodes);
        }
        else
        {
            var slotVersion = _buffer.CurrentVersion;
            for (var i = 0; i < _nodes.Count; ++i)
            {
                if (_nodeVersions[i] > slotVersion)
                {
                    _buffer.WriteElement(ref _nodes.At(i), i);
                }
            }
        }
        _buffer.CurrentVersion = _version;
    }
}
