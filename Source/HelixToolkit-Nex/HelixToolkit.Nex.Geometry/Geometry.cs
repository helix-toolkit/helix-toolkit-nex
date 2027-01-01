using System.Runtime.InteropServices;
using HelixToolkit.Nex.Shaders;
using HelixToolkit.Nex.Trace;

namespace HelixToolkit.Nex.Geometries;

[StructLayout(LayoutKind.Sequential, Pack = 16)]
[JsonConverter(typeof(Serialization.VertexPropsJsonConverter))]
public struct VertexProperties(Vector3 normal, Vector2 texCoord, Vector4 tangent)
{
    public static readonly uint SizeInBytes = NativeHelper.SizeOf<VertexProperties>();
    public static readonly Vector4 DefaultTangent = new(0, 0, 0, 1); // Default tangent with W=1 for right-handed bitangent
    static VertexProperties()
    {
        Debug.Assert(
            SizeInBytes == 48,
            $"Size of VertexProperties struct must be 64 but is {SizeInBytes}"
        );
        // Verify alignment
        unsafe
        {
            var v = new VertexProperties();
            var basePtr = (byte*)&v;
            var normalOffset = (byte*)&v.Normal - basePtr;
            var texCoordOffset = (byte*)&v.TexCoord - basePtr;
            var texCoord1Offset = (byte*)&v.TexCoord1 - basePtr;
            var tangentOffset = (byte*)&v.Tangent - basePtr;

            Debug.Assert(normalOffset == 0, "Normal must be at offset 0");
            Debug.Assert(texCoordOffset == 16, "TexCoord must be at offset 16");
            Debug.Assert(texCoord1Offset == 24, "TexCoord1 must be at offset 24");
            Debug.Assert(tangentOffset == 32, "Tangent must be at offset 32");
        }
    }

    public Vector3 Normal = normal;
    private readonly float _padding1 = 0;
    public Vector2 TexCoord = texCoord;
    /// <summary>
    /// Second texture coordinate set (glTF TEXCOORD_1), e.g. for baked occlusion/light maps.
    /// </summary>
    public Vector2 TexCoord1 = Vector2.Zero;
    /// <summary>
    /// Tangent vector with handedness in W (+1 or -1), as per glTF spec (TANGENT.w).
    /// Used to correctly orient the bitangent: B = cross(N, T.xyz) * T.w.
    /// </summary>
    public Vector4 Tangent = tangent;

    public VertexProperties(Vector3 normal, Vector2 texCoord)
        : this(normal, texCoord, DefaultTangent) { }

    public VertexProperties(Vector3 normal)
        : this(normal, Vector2.Zero, DefaultTangent) { }

    public VertexProperties()
        : this(Vector3.Zero, Vector2.Zero, DefaultTangent) { }

    public static readonly VertexProperties Empty = new(Vector3.Zero, Vector2.Zero, DefaultTangent);
}

[Flags]
public enum GeometryBufferType
{
    None = 0,
    Vertex = 1,
    VertexProp = 1 << 2,
    Index = 1 << 3,
    VertexColor = 1 << 4,
    Skin = 1 << 5,
    Morph = 1 << 6,
    All = Vertex | VertexProp | Index | VertexColor | Skin | Morph,
}

public readonly struct GeometryResourceType { }

[JsonConverter(typeof(Serialization.GeometryJsonConverter))]
public partial class Geometry : HxObservableObject, IDisposable
{
    private static readonly ILogger logger = LogManager.Create<Geometry>();
    private static readonly ITracer _tracer = TracerFactory.GetTracer(nameof(Geometry));
    private const string TRACE_BUFFER = "Buffer";
    private const string TRACE_BOUNDS = "Bounds";
    internal Handle<GeometryResourceType> Handle { set; get; } = Handle<GeometryResourceType>.Null;
    internal GeometryManager? Manager { set; get; } = null;

    public bool Valid => Handle.Valid && Manager is not null;

    public uint Id => Handle.Index;

    public string Name { set; get; } = string.Empty;

    /// <summary>
    /// Gets the topology configuration of the geometry.
    /// </summary>
    public Topology Topology { get; }

    [Observable]
    private FastList<Vertex> _vertices = [];

    [Observable]
    private FastList<VertexProperties> _vertexProps = [];

    [Observable]
    private FastList<uint> _indices = [];

    [Observable]
    private FastList<Vector4> _vertexColors = [];

    /// <summary>
    /// Per-vertex joint influences for bone skinning. Empty for non-skinned geometry.
    /// When not empty, the count must match the vertex count.
    /// </summary>
    [Observable]
    private FastList<GpuJointInfluence> _jointInfluences = [];

    /// <summary>
    /// Morph targets (blend shapes) displacing the vertices. Empty for non-morphed geometry.
    /// The weights are provided per mesh entity at render time.
    /// </summary>
    [Observable]
    private FastList<MorphTarget> _morphTargets = [];

    #region Buffers
    // The places in _buffers
    private const int VertexSlot = 0;
    private const int PropsSlot = 1;
    private const int IndexSlot = 2; // Only for dynamic geometry. Static geometry shares an index buffer
    private const int ColorSlot = 3;
    private const int JointSlot = 4;
    private const int MorphSlot = 5;
    private static readonly GeometryBufferType[] _slotTypes =
    [
        GeometryBufferType.Vertex,
        GeometryBufferType.VertexProp,
        GeometryBufferType.Index,
        GeometryBufferType.VertexColor,
        GeometryBufferType.Skin,
        GeometryBufferType.Morph,
    ];

    /// <summary>
    /// The buffers, each <see langword="null"/> until it has data. The render loop draws from them, so it is the
    /// only one that swaps them (see <see cref="UploadAndCommit"/>). Every thread may stage new data.
    /// </summary>
    private readonly GeometryBuffer?[] _buffers = new GeometryBuffer?[_slotTypes.Length];

    /// <summary>
    /// The types whose new data is staged, but not in use yet.
    /// </summary>
    private volatile GeometryBufferType _staged;

    /// <summary>
    /// The attributes that were not uploaded, because they do not fit the vertices.
    /// </summary>
    private GeometryBufferType _skipped;

    /// <summary>
    /// Guards staging and swapping.
    /// </summary>
    /// <remarks>
    /// Lock order: the lock of the manager, then this one. Never call a method that takes the manager's lock
    /// while holding this one.
    /// </remarks>
    private readonly object _bufferLock = new();

    // The part of the shared index buffer that belongs to a static geometry
    private int _sharedIndexCount;
    private int _sharedIndexedVertexCount;

    public uint IndexCount => (uint)_indices.Count;

    /// <summary>
    /// Gets the number of vertices in <see cref="VertexBuffer"/>. It differs from the count of
    /// <see cref="Vertices"/> until a change is uploaded.
    /// </summary>
    public int UploadedVertexCount => GetCount(VertexSlot);

    /// <summary>
    /// Gets how many indices can be drawn now. 0 while they refer to vertices that are not uploaded.
    /// </summary>
    public int DrawableIndexCount =>
        !HasIndexedVertices ? 0
        : IsDynamic ? GetCount(IndexSlot)
        : _sharedIndexCount;

    // The number of vertices the uploaded indices need
    private int IndexedVertexCount => IsDynamic ? _buffers[IndexSlot]?.Info ?? 0 : _sharedIndexedVertexCount;

    /// <summary>
    /// Gets the GPU address of <see cref="VertexPropsBuffer"/>, or 0 while it has fewer elements than
    /// <see cref="VertexBuffer"/>. Shaders do not check the size, so they have to use this address.
    /// </summary>
    public ulong VertexPropsAddress => GetAttributeAddress(PropsSlot);

    /// <summary>
    /// Gets the GPU address of <see cref="VertexColorBuffer"/>, or 0 while it has fewer elements than
    /// <see cref="VertexBuffer"/>. Shaders do not check the size, so they have to use this address.
    /// </summary>
    public ulong VertexColorAddress => GetAttributeAddress(ColorSlot);

    /// <summary>
    /// Gets the GPU address of <see cref="JointInfluenceBuffer"/>, or 0 while the vertices cannot be skinned,
    /// because the uploaded joint influences, vertices and indices do not fit together.
    /// </summary>
    public ulong JointInfluenceAddress =>
        HasIndexedVertices && GetCount(JointSlot) == UploadedVertexCount ? JointInfluenceBuffer.GpuAddress : 0;

    /// <summary>
    /// Gets the GPU address of <see cref="MorphDeltaBuffer"/>, or 0 while the vertices cannot be morphed,
    /// because the uploaded morph targets, vertices and indices do not fit together.
    /// </summary>
    public ulong MorphDeltaAddress =>
        HasIndexedVertices && GetCount(MorphSlot) == (long)UploadedMorphTargetCount * UploadedVertexCount
            ? MorphDeltaBuffer.GpuAddress
            : 0;

    /// <summary>
    /// Gets the number of morph targets in <see cref="MorphDeltaBuffer"/>.
    /// </summary>
    public int UploadedMorphTargetCount => _buffers[MorphSlot]?.Info ?? 0;

    // Shaders do not check the indices, so they must not refer to more vertices than were uploaded
    private bool HasIndexedVertices => UploadedVertexCount > 0 && UploadedVertexCount >= IndexedVertexCount;

    private BufferResource GetBuffer(int slot) => _buffers[slot]?.Buffer ?? BufferResource.Null;

    private int GetCount(int slot) => _buffers[slot]?.Count ?? 0;

    private ulong GetAttributeAddress(int slot)
    {
        return GetCount(slot) >= UploadedVertexCount ? GetBuffer(slot).GpuAddress : 0;
    }

    /// <summary>
    /// Gets what the shaders need to know about this geometry.
    /// </summary>
    public MeshInfo GetMeshInfo()
    {
        return new MeshInfo
        {
            BoxMax = BoundingBoxLocal.Maximum,
            BoxMin = BoundingBoxLocal.Minimum,
            SphereCenter = BoundingSphereLocal.Center,
            SphereRadius = BoundingSphereLocal.Radius,
            IndexBufferAddress = IndexBuffer.GpuAddress,
            VertexBufferAddress = VertexBuffer.GpuAddress,
            VertexColorBufferAddress = VertexColorAddress,
            VertexPropsBufferAddress = VertexPropsAddress,
        };
    }

    /// <summary>
    /// The entry of this geometry in the change log of its manager.
    /// </summary>
    internal WeakReference<Geometry> WeakSelf => _weakSelf ??= new WeakReference<Geometry>(this);
    private WeakReference<Geometry>? _weakSelf;

    public BufferResource VertexBuffer => GetBuffer(VertexSlot);

    /// <summary>
    /// Gets the buffer of the vertex properties. It may have fewer elements than <see cref="VertexBuffer"/>, so use
    /// <see cref="VertexPropsAddress"/> in shaders.
    /// </summary>
    public BufferResource VertexPropsBuffer => GetBuffer(PropsSlot);

    /// <summary>
    /// Gets the index buffer of a dynamic geometry. All static geometries share an index buffer.
    /// </summary>
    public BufferResource IndexBuffer => GetBuffer(IndexSlot);

    /// <summary>
    /// Gets the buffer of the vertex colors. It may have fewer elements than <see cref="VertexBuffer"/>, so use
    /// <see cref="VertexColorAddress"/> in shaders.
    /// </summary>
    public BufferResource VertexColorBuffer => GetBuffer(ColorSlot);

    /// <summary>
    /// Gets the buffer of the joint influences. It may have fewer elements than <see cref="VertexBuffer"/>, so use
    /// <see cref="JointInfluenceAddress"/> in shaders.
    /// </summary>
    public BufferResource JointInfluenceBuffer => GetBuffer(JointSlot);

    /// <summary>
    /// Gets a value indicating whether this geometry carries joint influences for bone skinning.
    /// </summary>
    public bool IsSkinned => _jointInfluences.Count > 0;

    /// <summary>
    /// Gets the buffer holding the deltas of all morph targets, target-major
    /// (<c>delta[target * vertexCount + vertex]</c>). It may not fit <see cref="VertexBuffer"/>, so use
    /// <see cref="MorphDeltaAddress"/> in shaders.
    /// </summary>
    public BufferResource MorphDeltaBuffer => GetBuffer(MorphSlot);

    /// <summary>
    /// Gets a value indicating whether this geometry has morph targets.
    /// </summary>
    public bool HasMorphTargets => _morphTargets.Count > 0;

    /// <summary>
    /// Gets a value indicating whether an asynchronous upload is in flight.
    /// </summary>
    public bool HasPendingBufferUpdate => Array.Exists(_buffers, static buffer => buffer?.IsUploading == true);
    #endregion

    private int _bufferDirty = (int)GeometryBufferType.All;
    private bool _disposedValue;

    public GeometryBufferType BufferDirty
    {
        set
        {
            Interlocked.Exchange(ref _bufferDirty, (int)value);
            Manager?.RequestUpdate();
            if (value.HasAllFlags(GeometryBufferType.Vertex))
            {
                IsBoundDirty = true;
            }
        }
        get => (GeometryBufferType)Volatile.Read(ref _bufferDirty);
    }

    public bool CanHaveIndexBuffer =>
        Topology is not Topology.Point and not Topology.TriangleStrip and not Topology.LineStrip;

    /// <summary>
    /// Gets or sets a value indicating whether the object is dynamic.
    /// If true, the geometry is expected to change frequently.
    /// If false, the geometry is static and does not change after creation. This can allow for certain optimizations such as mesh batching and shared buffers.
    /// Especially for index buffer, dynamic geometry will have its own index buffer, while all static geometries share a single index buffer externally.
    /// Gpu culling only supports static geometry with a single shared index buffer for batched indirect draw.
    /// </summary>
    public bool IsDynamic { set; get; } = false;

    /// <summary>
    /// Gets or sets a value indicating whether the normals are flat (per-face) normals generated
    /// from the vertex positions, with the vertices of each triangle stored consecutively (as
    /// <see cref="NormalGenerator.ComputeFlatNormals"/> produces). The deformation pass then
    /// recomputes the normals from the morphed triangles, since morph targets carry no normal deltas
    /// for generated normals.
    /// </summary>
    public bool HasFlatNormals { set; get; }

    /// <summary>
    /// Gets or sets a value indicating whether the tangents were generated from the vertex positions
    /// and texture coordinates (as <see cref="TangentGenerator.ComputeTangents"/> produces) rather
    /// than authored. The deformation pass then keeps them consistent with the morphed surface.
    /// </summary>
    public bool HasGeneratedTangents { set; get; }

    /// <summary>
    /// Gets or sets a value indicating whether the generated tangents were derived from
    /// <see cref="VertexProperties.TexCoord1"/> (the normal map uses the second UV set) instead of
    /// <see cref="VertexProperties.TexCoord"/>. Only meaningful when <see cref="HasGeneratedTangents"/> is set.
    /// </summary>
    public bool GeneratedTangentsUseSecondUv { set; get; }

    public bool IsBoundDirty { set; get; } = true;

    /// <summary>
    /// Gets or sets where the indices start in the shared index buffer. Always 0 for dynamic geometry, which has an
    /// index buffer of its own.
    /// </summary>
    public uint IndexOffset
    {
        set => _indexOffset = value;
        get => IsDynamic ? 0 : _indexOffset;
    }
    private uint _indexOffset;

    /// <summary>
    /// Gets or sets the bounding box of the object in local space coordinates.
    /// </summary>
    public BoundingBox BoundingBoxLocal
    {
        get => _boundingBoxLocal;
        set
        {
            if (!_boundingBoxLocal.Equals(value))
            {
                _boundingBoxLocal = value;
                Manager?.NotifyChanged(this); // The GPU has a copy for culling
            }
        }
    }
    private BoundingBox _boundingBoxLocal = BoundingBox.Empty;

    /// <summary>
    /// Gets or sets the bounding sphere of the object in local space.
    /// </summary>
    public BoundingSphere BoundingSphereLocal
    {
        get => _boundingSphereLocal;
        set
        {
            if (!_boundingSphereLocal.Equals(value))
            {
                _boundingSphereLocal = value;
                Manager?.NotifyChanged(this); // The GPU has a copy for culling
            }
        }
    }
    private BoundingSphere _boundingSphereLocal = BoundingSphere.Empty;

    public Geometry(Topology topology = Topology.Triangle, bool isDynamic = false)
    {
        Topology = topology;
        IsDynamic = isDynamic;
        if (isDynamic)
        {
            PropertyChanged += (s, e) =>
            {
                if (e.PropertyName is nameof(Vertices))
                {
                    MarkDirty(GeometryBufferType.Vertex);
                    IsBoundDirty = true;
                }
                else if (e.PropertyName is nameof(VertexProps))
                {
                    MarkDirty(GeometryBufferType.VertexProp);
                }
                else if (e.PropertyName is nameof(Indices))
                {
                    MarkDirty(GeometryBufferType.Index);
                }
                else if (e.PropertyName is nameof(VertexColors))
                {
                    MarkDirty(GeometryBufferType.VertexColor);
                }
                else if (e.PropertyName is nameof(JointInfluences))
                {
                    MarkDirty(GeometryBufferType.Skin);
                }
                else if (e.PropertyName is nameof(MorphTargets))
                {
                    MarkDirty(GeometryBufferType.Morph);
                }
            };
        }
    }

    public Geometry(bool isDynamic)
        : this(Topology.Triangle, isDynamic) { }

    public Geometry(
        IEnumerable<Vertex> vertices,
        IEnumerable<uint> indices,
        IEnumerable<Vector4>? colors = null,
        Topology topology = Topology.Triangle,
        bool isDynamic = false
    )
        : this(vertices, null, indices, colors, topology, isDynamic) { }

    public Geometry(
        IEnumerable<Vertex> vertices,
        IEnumerable<VertexProperties>? vertexProps,
        IEnumerable<uint> indices,
        IEnumerable<Vector4>? colors = null,
        Topology topology = Topology.Triangle,
        bool isDynamic = false
    )
        : this(topology, isDynamic)
    {
        _vertices.AddRange(vertices);
        if (vertexProps is not null)
        {
            _vertexProps.AddRange(vertexProps);
        }
        _indices.AddRange(indices);
        if (colors is not null)
        {
            _vertexColors.AddRange(colors);
            Debug.Assert(_vertices.Count == _vertexColors.Count);
        }
    }

    public Geometry(
        IEnumerable<Vertex> vertices,
        IEnumerable<VertexProperties> vertexProps,
        Topology topology = Topology.Point
    )
        : this(topology)
    {
        _vertices.AddRange(vertices);
        _vertexProps.AddRange(vertexProps);
    }

    public Geometry(IEnumerable<Vertex> vertices, Topology topology = Topology.Point)
        : this(topology)
    {
        _vertices.AddRange(vertices);
    }

    public Geometry(Geometry other)
        : this(other.Topology)
    {
        _vertices.AddRange(other._vertices);
        _vertexProps.AddRange(other._vertexProps);
        _indices.AddRange(other._indices);
        _vertexColors.AddRange(other._vertexColors);
        _jointInfluences.AddRange(other._jointInfluences);
        foreach (var target in other._morphTargets)
        {
            _morphTargets.Add(target.Clone());
        }
        HasFlatNormals = other.HasFlatNormals;
        HasGeneratedTangents = other.HasGeneratedTangents;
        GeneratedTangentsUseSecondUv = other.GeneratedTangentsUseSecondUv;
    }

    #region Buffer Creation
    /// <summary>
    /// Uploads the buffers that are marked as dirty.
    /// </summary>
    /// <inheritdoc cref="UpdateBuffers(IContext, GeometryBufferType)"/>
    public ResultCode UpdateBuffers(IContext context)
    {
        return UpdateBuffers(context, BufferDirty);
    }

    /// <summary>
    /// Uploads the given buffers now. Not needed for a geometry that belongs to a manager: the render loop uploads
    /// what is marked as dirty.
    /// </summary>
    /// <remarks>
    /// If the geometry belongs to a manager, the render loop starts to use the new buffers in the next frame, and
    /// they are not visible in the properties of the geometry before. Otherwise they are used immediately. Blocks
    /// until an asynchronous upload in flight has finished.
    /// </remarks>
    /// <param name="context">The graphics context used to create and fill the buffers.</param>
    /// <param name="types">The buffers to upload.</param>
    /// <returns>
    /// The first error, or <see cref="ResultCode.Ok"/>. A buffer that could not be uploaded keeps its former data
    /// and is marked as dirty again.
    /// </returns>
    public ResultCode UpdateBuffers(IContext context, GeometryBufferType types)
    {
        lock (_bufferLock)
        {
            if (HasPendingBufferUpdate)
            {
                // Its data is older, but may belong to buffers that are not uploaded now
                Task.WaitAll([.. GetUploads().Select(static upload => upload.WhenCompleted)]);
            }
            var result = Stage(context, types, async: false);
            if (Manager is null)
            {
                Commit(timeline: null);
            }
            Manager?.RequestUpdate();
            return result;
        }
    }

    /// <summary>
    /// Uploads the buffers that are marked as dirty with the transfer queue.
    /// </summary>
    /// <inheritdoc cref="UpdateBuffersAsync(IContext, GeometryBufferType)"/>
    public Task<ResultCode> UpdateBuffersAsync(IContext context)
    {
        return UpdateBuffersAsync(context, BufferDirty);
    }

    /// <summary>
    /// Uploads the given buffers with the transfer queue. Dynamic geometry is uploaded immediately instead, since
    /// its buffers are in mapped memory.
    /// </summary>
    /// <remarks><inheritdoc cref="UpdateBuffers(IContext, GeometryBufferType)" path="/remarks"/></remarks>
    /// <param name="context">The graphics context used to create and fill the buffers.</param>
    /// <param name="types">The buffers to upload.</param>
    /// <returns>
    /// A task that completes when the data is on the GPU, with the first error or <see cref="ResultCode.Ok"/>.
    /// <see cref="ResultCode.InvalidState"/> if another asynchronous upload is in flight. Nothing is uploaded then.
    /// </returns>
    public Task<ResultCode> UpdateBuffersAsync(IContext context, GeometryBufferType types)
    {
        lock (_bufferLock)
        {
            if (HasPendingBufferUpdate)
            {
                Manager?.RequestUpdate();
                return Task.FromResult(ResultCode.InvalidState);
            }
            var result = Stage(context, types, async: true);
            Manager?.RequestUpdate();
            // Finds the uploads inside the lock, since the render loop could drop a failed one right after it
            var uploads = WaitForPendingUploadsAsync();
            return result == ResultCode.Ok ? uploads : FailAfter(uploads, result);
        }

        // The uploads of the other buffers still read the data of the geometry
        static async Task<ResultCode> FailAfter(Task uploads, ResultCode error)
        {
            await uploads;
            return error;
        }
    }

    /// <summary>
    /// Waits until the asynchronous uploads in flight have finished.
    /// </summary>
    /// <returns>The first error, or <see cref="ResultCode.Ok"/>. The buffers that failed are marked dirty again.</returns>
    public async Task<ResultCode> WaitForPendingUploadsAsync()
    {
        IAsyncUploadHandle[] uploads;
        lock (_bufferLock)
        {
            uploads = [.. GetUploads()];
        }
        await Task.WhenAll(uploads.Select(static upload => upload.WhenCompleted));
        lock (_bufferLock)
        {
            DropFailedUploads();
            if (Manager is null && !HasPendingBufferUpdate)
            {
                Commit(timeline: null);
            }
        }
        return uploads.FirstOrDefault(static upload => upload.Result != ResultCode.Ok)?.Result ?? ResultCode.Ok;
    }

    /// <summary>
    /// Uploads what is dirty and starts to use all new data. Only for the render thread, before it records a
    /// frame. Does nothing while another thread uploads.
    /// </summary>
    /// <returns>The types that have changed.</returns>
    internal GeometryBufferType UploadAndCommit(IContext context)
    {
        if (_staged == GeometryBufferType.None && BufferDirty == GeometryBufferType.None)
        {
            return GeometryBufferType.None;
        }
        // Another thread holds the lock during a whole upload, which must not delay the frame
        if (!Monitor.TryEnter(_bufferLock))
        {
            Manager?.RequestUpdate(); // Look again in the next frame
            return GeometryBufferType.None;
        }
        try
        {
            if (HasPendingBufferUpdate)
            {
                Manager?.RequestUpdate();
                return GeometryBufferType.None;
            }
            foreach (var buffer in _buffers)
            {
                buffer?.Recycle(context.SubmitTimeline);
            }
            Stage(context, BufferDirty, async: false);
            return Commit(context.SubmitTimeline);
        }
        finally
        {
            Monitor.Exit(_bufferLock);
        }
    }

    /// <summary>
    /// Sets where the indices of a static geometry are in the shared index buffer.
    /// </summary>
    internal void SetSharedIndices(uint offset)
    {
        IndexOffset = offset;
        _sharedIndexCount = _indices.Count;
        _sharedIndexedVertexCount = GetIndexedVertexCount();
    }

    /// <summary>
    /// Gets how many vertices the indices need: the highest index plus one.
    /// </summary>
    private int GetIndexedVertexCount()
    {
        var indices = _indices.GetInternalArray().AsSpan(0, _indices.Count);
        if (indices.IsEmpty)
        {
            return 0;
        }
        var max = 0u;
        var vectors = MemoryMarshal.Cast<uint, Vector<uint>>(indices);
        var maxima = Vector<uint>.Zero;
        foreach (ref readonly var vector in vectors)
        {
            maxima = Vector.Max(maxima, vector);
        }
        for (var i = 0; i < Vector<uint>.Count; ++i)
        {
            max = Math.Max(max, maxima[i]);
        }
        foreach (var index in indices[(vectors.Length * Vector<uint>.Count)..])
        {
            max = Math.Max(max, index);
        }
        return (int)Math.Min(max + 1L, int.MaxValue);
    }

    // The methods below must be called with _bufferLock

    private GeometryBufferType Commit(SubmitTimeline? timeline)
    {
        DropFailedUploads();
        foreach (var buffer in _buffers)
        {
            buffer?.Commit(timeline);
        }
        var committed = _staged;
        _staged = GeometryBufferType.None;
        return committed;
    }

    private IEnumerable<IAsyncUploadHandle> GetUploads()
    {
        return _buffers.Select(static buffer => buffer?.Upload).OfType<IAsyncUploadHandle>();
    }

    private void DropFailedUploads()
    {
        for (var slot = 0; slot < _buffers.Length; ++slot)
        {
            if (_buffers[slot] is { Upload: { IsCompleted: true } upload } buffer && upload.Result != ResultCode.Ok)
            {
                buffer.Discard();
                OnUploadFailed(slot, upload.Result);
            }
        }
    }

    private void OnUploadFailed(int slot, ResultCode result)
    {
        _staged &= ~_slotTypes[slot];
        MarkDirty(_slotTypes[slot]); // The render loop tries again
        logger.LogError("Upload of {TYPE} failed for Geometry {ID}: {RESULT}", _slotTypes[slot], Id, result);
    }

    private ResultCode Stage(IContext context, GeometryBufferType types, bool async)
    {
        if (types == GeometryBufferType.None)
        {
            return ResultCode.Ok;
        }
        using var scope = _tracer.BeginScope(nameof(Stage), TRACE_BUFFER);
        if (types.HasAllFlags(GeometryBufferType.Vertex))
        {
            types |= GetSkippedAttributesThatFit();
        }
        // Before the data is read, so that a change made meanwhile by another thread sets its flag again
        Interlocked.And(ref _bufferDirty, ~(int)types);
        _skipped &= ~types;
        try
        {
            var result = ResultCode.Ok;
            if (types.HasAllFlags(GeometryBufferType.Vertex))
            {
                StageSlot(VertexSlot, _vertices.GetInternalArray(), _vertices.Count, 0);
            }
            if (types.HasAllFlags(GeometryBufferType.VertexProp))
            {
                StageAttribute(PropsSlot, _vertexProps);
            }
            if (types.HasAllFlags(GeometryBufferType.Index))
            {
                StageIndices();
            }
            if (types.HasAllFlags(GeometryBufferType.VertexColor))
            {
                StageAttribute(ColorSlot, _vertexColors);
            }
            if (types.HasAllFlags(GeometryBufferType.Skin))
            {
                StageAttribute(JointSlot, _jointInfluences);
            }
            if (types.HasAllFlags(GeometryBufferType.Morph))
            {
                if (!TryPackMorphDeltas(out var deltas) && _morphTargets.Count > 0)
                {
                    _skipped |= GeometryBufferType.Morph;
                }
                StageSlot(MorphSlot, deltas, deltas.Length, deltas.Length > 0 ? _morphTargets.Count : 0);
            }
            return result;

            void StageAttribute<T>(int slot, FastList<T> data)
                where T : unmanaged
            {
                if (data.Count != 0 && data.Count != _vertices.Count)
                {
                    HxDebug.Assert(
                        false,
                        $"The {_slotTypes[slot]} count {data.Count} must match the vertex count {_vertices.Count}"
                    );
                    _skipped |= _slotTypes[slot];
                    return;
                }
                StageSlot(slot, data.GetInternalArray(), data.Count, 0);
            }

            void StageIndices()
            {
                if (!IsDynamic)
                {
                    _staged |= GeometryBufferType.Index; // The manager uploads them to the shared buffer
                    return;
                }
                if (_indices.Count > 0 && !CanHaveIndexBuffer)
                {
                    return;
                }
                if (_indices.Count / 3 > Limits.MaxPrimitiveCount)
                {
                    logger.LogWarning(
                        "Geometry {ID} has {INDEX_COUNT} indices which exceeds the maximum of {MAX_INDEX_COUNT}. Primitive ID in GPU picking may be incorrect.",
                        Id,
                        _indices.Count,
                        Limits.MaxPrimitiveCount * 3
                    );
                }
                StageSlot(IndexSlot, _indices.GetInternalArray(), _indices.Count, GetIndexedVertexCount());
            }

            void StageSlot<T>(int slot, T[] data, int count, int info)
                where T : unmanaged
            {
                var slotResult = StageData(context, slot, data, count, info, async);
                if (slotResult != ResultCode.Ok)
                {
                    OnUploadFailed(slot, slotResult);
                    result = result == ResultCode.Ok ? slotResult : result;
                }
            }
        }
        catch
        {
            MarkDirty(types);
            throw;
        }
    }

    /// <summary>
    /// Gets the attributes that were changed before the vertices, and fit them now.
    /// </summary>
    private GeometryBufferType GetSkippedAttributesThatFit()
    {
        if (_skipped == GeometryBufferType.None)
        {
            return GeometryBufferType.None;
        }
        var count = _vertices.Count;
        var fitting = GeometryBufferType.None;
        fitting |= _vertexProps.Count == count ? GeometryBufferType.VertexProp : 0;
        fitting |= _vertexColors.Count == count ? GeometryBufferType.VertexColor : 0;
        fitting |= _jointInfluences.Count == count ? GeometryBufferType.Skin : 0;
        fitting |= _morphTargets.TrueForAll(target => target.IsValidFor(count)) ? GeometryBufferType.Morph : 0;
        return _skipped & fitting;
    }

    private ResultCode StageData<T>(IContext context, int slot, T[] data, int count, int info, bool async)
        where T : unmanaged
    {
        _staged |= _slotTypes[slot];
        if (_buffers[slot] is null && count == 0)
        {
            return ResultCode.Ok;
        }
        _buffers[slot] ??= new GeometryBuffer<T>();
        var usage = slot switch
        {
            IndexSlot => BufferUsageBits.Index | BufferUsageBits.Storage,
            JointSlot or MorphSlot => BufferUsageBits.Storage,
            _ => BufferUsageBits.Vertex | BufferUsageBits.Storage,
        };
        return ((GeometryBuffer<T>)_buffers[slot]!).Stage(
            context,
            data,
            count,
            info,
            usage,
            IsDynamic,
            async,
            GraphicsSettings.EnableDebug ? $"{_slotTypes[slot]}_{Id}_{Name}" : string.Empty
        );
    }

    /// <summary>
    /// Packs the deltas of all morph targets into the target-major GPU layout.
    /// </summary>
    /// <returns><see langword="false"/> when there are no morph targets or a target does not match the vertex count.</returns>
    private bool TryPackMorphDeltas(out GpuMorphDelta[] deltas)
    {
        deltas = [];
        var vertexCount = _vertices.Count;
        if (_morphTargets.Count == 0 || vertexCount == 0)
        {
            return false;
        }
        foreach (var target in _morphTargets)
        {
            if (!target.IsValidFor(vertexCount))
            {
                HxDebug.Assert(false, "Morph target delta count must match vertex count");
                logger.LogError(
                    "Morph target {TARGET} of geometry {ID} does not match vertex count {COUNT}; morph targets are ignored.",
                    target.Name,
                    Id,
                    vertexCount
                );
                return false;
            }
        }
        deltas = new GpuMorphDelta[_morphTargets.Count * vertexCount];
        for (var t = 0; t < _morphTargets.Count; ++t)
        {
            var target = _morphTargets[t];
            var offset = t * vertexCount;
            for (var v = 0; v < vertexCount; ++v)
            {
                ref var delta = ref deltas[offset + v];
                if (target.PositionDeltas.Count > 0)
                {
                    delta.Position = target.PositionDeltas[v];
                }
                if (target.NormalDeltas.Count > 0)
                {
                    delta.Normal = target.NormalDeltas[v];
                }
                if (target.TangentDeltas.Count > 0)
                {
                    delta.Tangent = target.TangentDeltas[v];
                }
            }
        }
        return true;
    }
    #endregion

    #region Create Bounding Box
    /// <summary>
    /// Creates a bounding box that encompasses all vertices in the current object.
    /// </summary>
    /// <remarks>If no vertices are present, the bounding box is set to <see cref="BoundingBox.Empty"/>.
    /// Otherwise, the bounding box is calculated to enclose all vertices.</remarks>
    public void CreateBoundingBox()
    {
        if (_vertices.Count == 0)
        {
            BoundingBoxLocal = BoundingBox.Empty;
            return;
        }
        BoundingBoxLocal = BoundingBox.FromPoints(_vertices);
    }

    /// <summary>
    /// Creates a bounding sphere that encompasses all vertices in the current object.
    /// </summary>
    /// <remarks>If no vertices are present, the bounding sphere is set to an empty state.</remarks>
    public void CreateBoundingSphere()
    {
        if (_vertices.Count == 0)
        {
            BoundingSphereLocal = BoundingSphere.Empty;
            return;
        }
        BoundingSphereLocal = BoundingSphere.FromPoints(_vertices);
    }

    /// <summary>
    /// Updates the bounding box and bounding sphere for the object if the bounds are marked as dirty.
    /// </summary>
    /// <remarks>This method recalculates the bounding box and bounding sphere only when the bounds are
    /// flagged as dirty.  After the update, the dirty flag is cleared. Call this method to ensure the bounding data is
    /// up-to-date  before performing operations that depend on accurate bounds.</remarks>
    public void UpdateBounds()
    {
        if (!IsBoundDirty)
        {
            return;
        }
        using var scope = _tracer.BeginScope(nameof(CreateBoundingBox), TRACE_BOUNDS);
        CreateBoundingBox();
        CreateBoundingSphere();
        IsBoundDirty = false;
    }

    /// <summary>
    /// Marks the specified geometry buffer type as dirty, indicating that it requires updating.
    /// </summary>
    /// <remarks>If the specified buffer type is <see cref="GeometryBufferType.Vertex"/>, the binding state is
    /// also marked as dirty.</remarks>
    /// <param name="type">The type of geometry buffer to mark as dirty.</param>
    public void MarkDirty(GeometryBufferType type)
    {
        Interlocked.Or(ref _bufferDirty, (int)type);
        Manager?.RequestUpdate();
        if (type.HasAllFlags(GeometryBufferType.Vertex))
        {
            IsBoundDirty = true;
        }
    }
    #endregion


    internal void Release()
    {
        lock (_bufferLock)
        {
            foreach (var buffer in _buffers)
            {
                buffer?.Release();
            }
            _staged = GeometryBufferType.None;
            _skipped = GeometryBufferType.None;
            _sharedIndexCount = 0;
            _sharedIndexedVertexCount = 0;
            Handle = Handle<GeometryResourceType>.Null;
            Manager = null;
            // The buffers are gone, so adding the geometry again has to upload everything
            MarkDirty(GeometryBufferType.All);
        }
    }

    protected virtual void Dispose(bool disposing)
    {
        if (!_disposedValue)
        {
            if (disposing)
            {
                // Defer removal so the pool/static-index bookkeeping (and the resulting reindex)
                // happens at a controlled frame boundary via GeometryManager.ProcessPendingRemovals,
                // instead of mutating shared GPU state mid-frame. The GPU buffer free performed by
                // Release() (inside the deferred Remove) is itself frame-deferred by the context.
                // When there is no owning manager, free immediately.
                if (Manager is not null)
                {
                    Manager.RemoveDeferred(this);
                }
                else
                {
                    Release();
                }
            }

            // TODO: free unmanaged resources (unmanaged objects) and override finalizer
            // TODO: set large fields to null
            _disposedValue = true;
        }
    }

    // // TODO: override finalizer only if 'Dispose(bool disposing)' has code to free unmanaged resources
    // ~Geometry()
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
