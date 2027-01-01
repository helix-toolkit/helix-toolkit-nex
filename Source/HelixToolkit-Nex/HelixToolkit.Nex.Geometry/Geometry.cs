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
    private ElementBuffer<Vector4>? _vertexBuffer;
    private ElementBuffer<VertexProperties>? _vertexPropsBuffer;

    /// <summary>
    /// Index buffer is only used for dynamic geometry. All static geometry shares single index buffer externally.
    /// </summary>
    private ElementBuffer<uint>? _indexBuffer;
    private ElementBuffer<Vector4>? _vertColorsBuffer;
    private ElementBuffer<GpuJointInfluence>? _jointInfluenceBuffer;
    private ElementBuffer<GpuMorphDelta>? _morphDeltaBuffer;

    /// <summary>
    /// The async uploads still in flight, if any.
    /// </summary>
    /// <remarks>
    /// Shared by the render loop and the continuation of the async upload. Whoever takes the update out
    /// of the field with an interlocked operation is the one that applies it.
    /// </remarks>
    private volatile PendingBufferUpdate? _pendingBufferUpdate;

    /// <summary>
    /// Serializes everything that creates, fills or releases the GPU buffers.
    /// </summary>
    /// <remarks>
    /// Lock order: the lock of the manager, then this one, then the locks of the manager's change log and of
    /// its event channel. Never call a method that takes the manager's lock while holding this one.
    /// </remarks>
    private readonly object _bufferLock = new();

    public uint IndexCount => (uint)_indices.Count;

    /// <summary>
    /// Gets the number of vertices in <see cref="VertexBuffer"/>. It differs from the count of
    /// <see cref="Vertices"/> while a change is not uploaded yet.
    /// </summary>
    public int UploadedVertexCount { get; private set; }

    /// <summary>
    /// The number of indices in <see cref="IndexBuffer"/>. Always 0 for static geometry, whose indices are in
    /// the shared index buffer.
    /// </summary>
    private int _uploadedIndexCount;

    /// <summary>
    /// Gets how many indices can be drawn now. 0 while the vertices that they refer to are not uploaded yet.
    /// </summary>
    public int DrawableIndexCount =>
        IsDynamic ? _drawableIndexCount
        : UploadedVertexCount > 0 ? _indices.Count
        : 0;
    private int _drawableIndexCount;

    // The number of vertices the uploaded indices may refer to
    private int _indexedVertexCount;

    private int _uploadedPropsCount;
    private int _uploadedColorCount;
    private int _uploadedJointCount;
    private int _uploadedMorphDeltaCount;
    private int _uploadedMorphTargetCount;

    /// <summary>
    /// Gets the GPU address of <see cref="VertexPropsBuffer"/>, or 0 while it has fewer elements than
    /// <see cref="VertexBuffer"/>. Shaders do not check the size, so they have to use this address.
    /// </summary>
    public ulong VertexPropsAddress => GetAttributeAddress(_vertexPropsBuffer, _uploadedPropsCount);

    /// <summary>
    /// Gets the GPU address of <see cref="VertexColorBuffer"/>, or 0 while it has fewer elements than
    /// <see cref="VertexBuffer"/>. Shaders do not check the size, so they have to use this address.
    /// </summary>
    public ulong VertexColorAddress => GetAttributeAddress(_vertColorsBuffer, _uploadedColorCount);

    /// <summary>
    /// Gets the GPU address of <see cref="JointInfluenceBuffer"/>, or 0 while the vertices cannot be skinned,
    /// because the uploaded joint influences, vertices and indices do not fit together.
    /// </summary>
    public ulong JointInfluenceAddress =>
        CanDeform && _uploadedJointCount == UploadedVertexCount ? JointInfluenceBuffer.GpuAddress : 0;

    /// <summary>
    /// Gets the GPU address of <see cref="MorphDeltaBuffer"/>, or 0 while the vertices cannot be morphed,
    /// because the uploaded morph targets, vertices and indices do not fit together.
    /// </summary>
    public ulong MorphDeltaAddress =>
        CanDeform && _uploadedMorphDeltaCount == (long)_uploadedMorphTargetCount * UploadedVertexCount
            ? MorphDeltaBuffer.GpuAddress
            : 0;

    /// <summary>
    /// Gets the number of morph targets in <see cref="MorphDeltaBuffer"/>.
    /// </summary>
    public int UploadedMorphTargetCount => _uploadedMorphTargetCount;

    // The deformed copy has as many vertices as were uploaded, so the indices must not refer to more
    private bool CanDeform => UploadedVertexCount > 0 && UploadedVertexCount >= _indexedVertexCount;

    private ulong GetAttributeAddress<T>(ElementBuffer<T>? buffer, int count)
        where T : unmanaged
    {
        return
            buffer is not null
            && buffer.Buffer.Valid
            && count >= UploadedVertexCount
            && buffer.Capacity >= _indexedVertexCount
            ? buffer.Buffer.GpuAddress
            : 0;
    }

    /// <summary>
    /// The entry of this geometry in the change log of its manager.
    /// </summary>
    internal WeakReference<Geometry> WeakSelf => _weakSelf ??= new WeakReference<Geometry>(this);
    private WeakReference<Geometry>? _weakSelf;

    public BufferResource VertexBuffer => _vertexBuffer?.Buffer ?? BufferResource.Null;

    /// <summary>
    /// Gets the buffer of the vertex properties. It may have fewer elements than <see cref="VertexBuffer"/>, so use
    /// <see cref="VertexPropsAddress"/> in shaders.
    /// </summary>
    public BufferResource VertexPropsBuffer => _vertexPropsBuffer?.Buffer ?? BufferResource.Null;

    public BufferResource IndexBuffer => _indexBuffer?.Buffer ?? BufferResource.Null;

    /// <summary>
    /// Gets the buffer of the vertex colors. It may have fewer elements than <see cref="VertexBuffer"/>, so use
    /// <see cref="VertexColorAddress"/> in shaders.
    /// </summary>
    public BufferResource VertexColorBuffer => _vertColorsBuffer?.Buffer ?? BufferResource.Null;

    /// <summary>
    /// Gets the buffer of the joint influences. It may have fewer elements than <see cref="VertexBuffer"/>, so use
    /// <see cref="JointInfluenceAddress"/> in shaders.
    /// </summary>
    public BufferResource JointInfluenceBuffer =>
        _jointInfluenceBuffer?.Buffer ?? BufferResource.Null;

    /// <summary>
    /// Gets a value indicating whether this geometry carries joint influences for bone skinning.
    /// </summary>
    public bool IsSkinned => _jointInfluences.Count > 0;

    /// <summary>
    /// Gets the buffer holding the deltas of all morph targets, target-major
    /// (<c>delta[target * vertexCount + vertex]</c>). It may not fit <see cref="VertexBuffer"/>, so use
    /// <see cref="MorphDeltaAddress"/> in shaders.
    /// </summary>
    public BufferResource MorphDeltaBuffer => _morphDeltaBuffer?.Buffer ?? BufferResource.Null;

    /// <summary>
    /// Gets a value indicating whether this geometry has morph targets.
    /// </summary>
    public bool HasMorphTargets => _morphTargets.Count > 0;

    /// <summary>
    /// Gets a value indicating whether there is a pending async buffer update in progress.
    /// </summary>
    public bool HasPendingBufferUpdate => _pendingBufferUpdate is not null;
    #endregion

    private int _bufferDirty = (int)GeometryBufferType.All;
    private bool _disposedValue;

    public GeometryBufferType BufferDirty
    {
        set
        {
            Volatile.Write(ref _bufferDirty, (int)value);
            if (value.HasAllFlags(GeometryBufferType.Vertex))
            {
                IsBoundDirty = true;
            }
        }
        get => (GeometryBufferType)Volatile.Read(ref _bufferDirty);
    }

    private void ClearDirty(GeometryBufferType types)
    {
        Interlocked.And(ref _bufferDirty, ~(int)types);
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
    /// Used to indicate the index offset in shared index buffer. For dynamic geometry, it should always be 0.
    /// </summary>
    public uint IndexOffset { set; get; } = 0;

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
                PublishUpdated(); // The GPU has a copy for culling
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
                PublishUpdated(); // The GPU has a copy for culling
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
    /// Updates the internal buffers using the specified graphics context.
    /// </summary>
    /// <param name="context">The graphics context to use for updating the buffers. Cannot be null.</param>
    /// <returns>A <see cref="ResultCode"/> value indicating the result of the buffer update operation.</returns>
    public ResultCode UpdateBuffers(IContext context)
    {
        return UpdateBuffers(context, BufferDirty);
    }

    /// <summary>
    /// Updates the geometry buffers of the current object for the specified buffer types.
    /// </summary>
    /// <remarks>This method disposes and recreates the specified geometry buffers (such as vertex, index, or
    /// bi-normal buffers) based on the provided <paramref name="types"/>. Buffers are only recreated if the
    /// corresponding data is present and valid. If a buffer cannot be created, the method returns the corresponding
    /// error code and stops further processing. Blocks until a pending asynchronous update has finished.</remarks>
    /// <param name="context">The graphics context used to create and manage the buffers. Must not be <c>null</c>.</param>
    /// <param name="types">A bitwise combination of <see cref="GeometryBufferType"/> values indicating which buffers to update.</param>
    /// <returns>A <see cref="ResultCode"/> value indicating the result of the buffer update operation. Returns <see
    /// cref="ResultCode.Ok"/> if all specified buffers are updated successfully; otherwise, returns an error code.</returns>
    public ResultCode UpdateBuffers(IContext context, GeometryBufferType types)
    {
        lock (_bufferLock)
        {
            try
            {
                // An older upload still in flight would overwrite the data written now
                if (_pendingBufferUpdate is { } pending)
                {
                    Task.WaitAll([.. pending.Uploads.Select(u => u.Handle.WhenCompleted)]);
                    TryApply(pending);
                }
                return UpdateBuffersLocked(context, types);
            }
            catch
            {
                MarkDirty(types);
                throw;
            }
        }
    }

    // Every dirty flag is cleared before its data is read, so that a change made meanwhile by another
    // thread sets it again. The callers restore the flags when an upload throws.
    private ResultCode UpdateBuffersLocked(IContext context, GeometryBufferType types)
    {
        using var scope = _tracer.BeginScope(nameof(UpdateBuffers), TRACE_BUFFER);
        var storageType = IsDynamic ? StorageType.HostVisible : StorageType.Device;
        bool dirty = types != GeometryBufferType.None;
        var result = ResultCode.Ok;
        var vertexCount = UploadedVertexCount;
        var indexCount = _uploadedIndexCount;
        if (types.HasAllFlags(GeometryBufferType.Vertex))
        {
            ClearDirty(GeometryBufferType.Vertex);
            if (_vertices.Count == 0)
            {
                Disposer.DisposeAndRemove(ref _vertexBuffer);
                vertexCount = 0;
            }
            else
            {
                _vertexBuffer ??= new ElementBuffer<Vector4>(
                    context,
                    _vertices.Count,
                    BufferUsageBits.Vertex | BufferUsageBits.Storage,
                    IsDynamic,
                    debugName: $"Vert_{Id}_{Name}"
                );
                var count = _vertices.Count;
                var uploaded = CheckUpload(ref result, GeometryBufferType.Vertex, _vertexBuffer.Upload(_vertices));
                vertexCount = FinishUpload(ref _vertexBuffer, uploaded, count, vertexCount);
            }
        }
        if (types.HasAllFlags(GeometryBufferType.VertexProp))
        {
            ClearDirty(GeometryBufferType.VertexProp);
            if (_vertexProps.Count == 0)
            {
                Disposer.DisposeAndRemove(ref _vertexPropsBuffer);
            }
            else
            {
                if (_vertexProps.Count != _vertices.Count)
                {
                    HxDebug.Assert(false, "Vertex properties count must match vertex count");
                }
                else
                {
                    _vertexPropsBuffer ??= new ElementBuffer<VertexProperties>(
                        context,
                        _vertexProps.Count,
                        BufferUsageBits.Vertex | BufferUsageBits.Storage,
                        IsDynamic,
                        debugName: $"VertProps_{Id}_{Name}"
                    );
                    var count = _vertexProps.Count;
                    var uploaded = CheckUpload(
                        ref result,
                        GeometryBufferType.VertexProp,
                        _vertexPropsBuffer.Upload(_vertexProps)
                    );
                    _uploadedPropsCount = FinishUpload(ref _vertexPropsBuffer, uploaded, count, _uploadedPropsCount);
                }
            }
        }
        if (types.HasAllFlags(GeometryBufferType.Index))
        {
            ClearDirty(GeometryBufferType.Index);
            if (_indices.Count == 0)
            {
                Disposer.DisposeAndRemove(ref _indexBuffer);
                indexCount = 0;
                _indexedVertexCount = 0;
            }
            else
            {
                if (CanHaveIndexBuffer && IsDynamic && _indices.Count > 0)
                {
                    if (_indices.Count / 3 > Limits.MaxPrimitiveCount)
                    {
                        logger.LogWarning(
                            "Geometry {ID} has {INDEX_COUNT} indices which exceeds the maximum of {MAX_INDEX_COUNT}. Primitive ID in GPU picking may be incorrect.",
                            Id,
                            _indices.Count,
                            Limits.MaxPrimitiveCount * 3
                        );
                    }
                    _indexBuffer ??= new ElementBuffer<uint>(
                        context,
                        _indices.Count,
                        BufferUsageBits.Index | BufferUsageBits.Storage,
                        IsDynamic,
                        debugName: $"Indices_{Id}_{Name}"
                    );
                    var count = _indices.Count;
                    var indexedVertexCount = _vertices.Count;
                    var uploaded = CheckUpload(ref result, GeometryBufferType.Index, _indexBuffer.Upload(_indices));
                    indexCount = FinishUpload(ref _indexBuffer, uploaded, count, indexCount);
                    if (uploaded)
                    {
                        _indexedVertexCount = indexedVertexCount;
                    }
                }
            }
        }
        if (types.HasAllFlags(GeometryBufferType.VertexColor))
        {
            ClearDirty(GeometryBufferType.VertexColor);
            if (_vertexColors.Count == 0)
            {
                Disposer.DisposeAndRemove(ref _vertColorsBuffer);
            }
            else
            {
                if (_vertexColors.Count != _vertices.Count)
                {
                    HxDebug.Assert(false, "Vertex colors count must match vertex count");
                }
                else
                {
                    _vertColorsBuffer ??= new ElementBuffer<Vector4>(
                        context,
                        _vertexColors.Count,
                        BufferUsageBits.Vertex | BufferUsageBits.Storage,
                        IsDynamic,
                        debugName: $"VertColor_{Id}_{Name}"
                    );
                    var count = _vertexColors.Count;
                    var uploaded = CheckUpload(
                        ref result,
                        GeometryBufferType.VertexColor,
                        _vertColorsBuffer.Upload(_vertexColors)
                    );
                    _uploadedColorCount = FinishUpload(ref _vertColorsBuffer, uploaded, count, _uploadedColorCount);
                }
            }
        }
        if (types.HasAllFlags(GeometryBufferType.Skin))
        {
            ClearDirty(GeometryBufferType.Skin);
            if (_jointInfluences.Count == 0)
            {
                Disposer.DisposeAndRemove(ref _jointInfluenceBuffer);
            }
            else
            {
                if (_jointInfluences.Count != _vertices.Count)
                {
                    HxDebug.Assert(false, "Joint influence count must match vertex count");
                }
                else
                {
                    _jointInfluenceBuffer ??= new ElementBuffer<GpuJointInfluence>(
                        context,
                        _jointInfluences.Count,
                        BufferUsageBits.Storage,
                        IsDynamic,
                        debugName: $"JointInfluence_{Id}_{Name}"
                    );
                    var uploaded = CheckUpload(
                        ref result,
                        GeometryBufferType.Skin,
                        _jointInfluenceBuffer.Upload(_jointInfluences)
                    );
                    _uploadedJointCount = FinishUpload(
                        ref _jointInfluenceBuffer,
                        uploaded,
                        _vertices.Count,
                        _uploadedJointCount
                    );
                }
            }
        }
        if (types.HasAllFlags(GeometryBufferType.Morph))
        {
            ClearDirty(GeometryBufferType.Morph);
            if (!TryPackMorphDeltas(out var deltas))
            {
                Disposer.DisposeAndRemove(ref _morphDeltaBuffer);
            }
            else
            {
                _morphDeltaBuffer ??= new ElementBuffer<GpuMorphDelta>(
                    context,
                    deltas.Length,
                    BufferUsageBits.Storage,
                    IsDynamic,
                    debugName: $"MorphDelta_{Id}_{Name}"
                );
                var uploaded = CheckUpload(
                    ref result,
                    GeometryBufferType.Morph,
                    _morphDeltaBuffer.Upload(deltas, 0, deltas.Length, 0)
                );
                SetUploadedMorphs(uploaded, deltas.Length, _morphTargets.Count);
            }
        }
        if (dirty)
        {
            SetUploadedCounts(vertexCount, indexCount);
        }
        return result;
    }

    /// <summary>
    /// Asynchronously updates the geometry buffers using the transfer queue for GPU uploads.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The buffers are created if needed and filled through <see cref="IContext.UploadAsync"/>. Once all
    /// uploads are complete, <see cref="TryCompletePendingBufferUpdate"/> or
    /// <see cref="ApplyPendingBuffers"/> finishes the update and publishes it.
    /// </para>
    /// <para>
    /// For dynamic (HostVisible) geometry, this method falls back to the synchronous <see cref="UpdateBuffers"/>
    /// path since mapped memory writes don't benefit from async transfer.
    /// </para>
    /// <para>
    /// While a previous async update is still pending this returns <see cref="ResultCode.InvalidState"/>
    /// and schedules nothing.
    /// </para>
    /// </remarks>
    /// <param name="context">The graphics context used to create and manage the buffers. Must not be <c>null</c>.</param>
    /// <param name="types">A bitwise combination of <see cref="GeometryBufferType"/> values indicating which buffers to update.</param>
    /// <returns>A <see cref="ResultCode"/> indicating whether buffer creation and upload scheduling succeeded.</returns>
    internal ResultCode ScheduleBufferUploadsInternal(IContext context, GeometryBufferType types)
    {
        lock (_bufferLock)
        {
            var pending = new PendingBufferUpdate
            {
                VertexCount = UploadedVertexCount,
                PropsCount = _uploadedPropsCount,
                ColorCount = _uploadedColorCount,
            };
            try
            {
                return ScheduleBufferUploadsLocked(context, types, pending);
            }
            catch
            {
                pending.DisposeNewBuffers();
                MarkDirty(types);
                throw;
            }
        }
    }

    /// <returns>Whether the upload succeeded.</returns>
    private bool CheckUpload(
        ref ResultCode result,
        GeometryBufferType type,
        ResultCode uploadResult
    )
    {
        if (uploadResult != ResultCode.Ok)
        {
            logger.LogError("Buffer upload failed for Geometry {ID}: {RESULT}", Id, uploadResult);
            result = uploadResult;
            MarkDirty(type); // The render loop tries again
            return false;
        }
        return true;
    }

    /// <summary>
    /// Gets how many elements the buffer has after an upload. A buffer that failed to grow has lost its old
    /// contents as well. It is removed, so that the next attempt creates it again.
    /// </summary>
    private static int FinishUpload<T>(ref ElementBuffer<T>? buffer, bool uploaded, int count, int previousCount)
        where T : unmanaged
    {
        if (uploaded)
        {
            return count;
        }
        if (buffer is not null && buffer.Buffer.Valid)
        {
            return previousCount;
        }
        Disposer.DisposeAndRemove(ref buffer);
        return 0;
    }

    private void SetUploadedMorphs(bool uploaded, int deltaCount, int targetCount)
    {
        _uploadedMorphTargetCount = FinishUpload(
            ref _morphDeltaBuffer,
            uploaded,
            targetCount,
            _uploadedMorphTargetCount
        );
        if (uploaded || _uploadedMorphTargetCount == 0)
        {
            _uploadedMorphDeltaCount = uploaded ? deltaCount : 0;
        }
    }

    /// <summary>
    /// Sets the counts after the buffers have changed and publishes the change.
    /// </summary>
    /// <remarks>
    /// Must be called with <see cref="_bufferLock"/>. The new buffers are published before the new size: a
    /// frame that draws the new size then also uploads the new addresses.
    /// </remarks>
    private void SetUploadedCounts(int vertexCount, int indexCount)
    {
        // The capacity, since a vertex buffer that is no longer full can still be read safely
        var drawable =
            vertexCount > 0 && _vertexBuffer is not null && _vertexBuffer.Capacity >= _indexedVertexCount
                ? indexCount
                : 0;
        var sizeChanged =
            UploadedVertexCount != vertexCount
            || _uploadedIndexCount != indexCount
            || _drawableIndexCount != drawable;
        UploadedVertexCount = vertexCount;
        _uploadedIndexCount = indexCount;
        _drawableIndexCount = drawable;
        PublishUpdated();
        if (sizeChanged)
        {
            Manager?.NotifyElementCountChanged(this);
        }
    }

    /// <summary>
    /// Gets the buffer for an async upload. A buffer that is too small stays in use until the upload of its
    /// replacement has completed, since the GPU draws from it meanwhile.
    /// </summary>
    private static ElementBuffer<T> GetUploadTarget<T>(
        IContext context,
        ref ElementBuffer<T>? current,
        ref ElementBuffer<T>? replacement,
        int count,
        BufferUsageBits usage,
        string debugName
    )
        where T : unmanaged
    {
        if (current is not null && current.Capacity >= count)
        {
            return current;
        }
        var buffer = new ElementBuffer<T>(context, count, usage, debugName: debugName);
        if (current is null)
        {
            current = buffer;
        }
        else
        {
            replacement = buffer;
        }
        return buffer;
    }

    private static int FinishAsyncUpload<T>(
        ref ElementBuffer<T>? current,
        ref ElementBuffer<T>? replacement,
        bool uploaded,
        int count,
        int previousCount
    )
        where T : unmanaged
    {
        if (replacement is not null)
        {
            if (uploaded)
            {
                current?.Dispose();
                current = replacement;
            }
            else
            {
                replacement.Dispose();
            }
            replacement = null;
        }
        return FinishUpload(ref current, uploaded, count, previousCount);
    }

    private ResultCode ScheduleBufferUploadsLocked(
        IContext context,
        GeometryBufferType types,
        PendingBufferUpdate pending
    )
    {
        // Dynamic buffers use mapped memory — no benefit from async transfer
        if (IsDynamic)
        {
            return UpdateBuffersLocked(context, types);
        }
        if (_pendingBufferUpdate != null)
        {
            return ResultCode.InvalidState;
        }

        using var scope = _tracer.BeginScope(nameof(ScheduleBufferUploadsInternal), TRACE_BUFFER);

        var hasAnyUpload = false;

        if (types.HasAllFlags(GeometryBufferType.Vertex))
        {
            ClearDirty(GeometryBufferType.Vertex);
            if (_vertices.Count == 0)
            {
                Disposer.DisposeAndRemove(ref _vertexBuffer);
                pending.VertexCount = 0;
            }
            else
            {
                var target = GetUploadTarget(
                    context,
                    ref _vertexBuffer,
                    ref pending.NewVertexBuffer,
                    _vertices.Count,
                    BufferUsageBits.Vertex | BufferUsageBits.Storage,
                    $"Geo_{Id}_Vert"
                );
                pending.VertexCount = _vertices.Count;
                pending.Uploads.Add((GeometryBufferType.Vertex, target.UploadAsync(_vertices)));
                hasAnyUpload = true;
            }
        }

        if (types.HasAllFlags(GeometryBufferType.VertexProp))
        {
            ClearDirty(GeometryBufferType.VertexProp);
            if (_vertexProps.Count == 0)
            {
                Disposer.DisposeAndRemove(ref _vertexPropsBuffer);
            }
            else
            {
                if (_vertexProps.Count != _vertices.Count)
                {
                    HxDebug.Assert(false, "Vertex properties count must match vertex count");
                }
                else
                {
                    var target = GetUploadTarget(
                        context,
                        ref _vertexPropsBuffer,
                        ref pending.NewPropsBuffer,
                        _vertexProps.Count,
                        BufferUsageBits.Vertex | BufferUsageBits.Storage,
                        $"Geo_{Id}_VertProps"
                    );
                    pending.PropsCount = _vertexProps.Count;
                    pending.Uploads.Add((GeometryBufferType.VertexProp, target.UploadAsync(_vertexProps)));
                    hasAnyUpload = true;
                }
            }
        }

        if (types.HasAllFlags(GeometryBufferType.VertexColor))
        {
            ClearDirty(GeometryBufferType.VertexColor);
            if (_vertexColors.Count == 0)
            {
                Disposer.DisposeAndRemove(ref _vertColorsBuffer);
            }
            else
            {
                if (_vertexColors.Count != _vertices.Count)
                {
                    HxDebug.Assert(
                        false,
                        $"Vertex colors count {_vertexColors.Count} must match vertex count {_vertices.Count}"
                    );
                }
                else
                {
                    var target = GetUploadTarget(
                        context,
                        ref _vertColorsBuffer,
                        ref pending.NewColorBuffer,
                        _vertexColors.Count,
                        BufferUsageBits.Vertex | BufferUsageBits.Storage,
                        $"Geo_{Id}_VertColor"
                    );
                    pending.ColorCount = _vertexColors.Count;
                    pending.Uploads.Add((GeometryBufferType.VertexColor, target.UploadAsync(_vertexColors)));
                    hasAnyUpload = true;
                }
            }
        }

        if (types.HasAllFlags(GeometryBufferType.Skin))
        {
            ClearDirty(GeometryBufferType.Skin);
            if (_jointInfluences.Count == 0)
            {
                Disposer.DisposeAndRemove(ref _jointInfluenceBuffer);
            }
            else
            {
                if (_jointInfluences.Count != _vertices.Count)
                {
                    HxDebug.Assert(
                        false,
                        $"Joint influence count {_jointInfluences.Count} must match vertex count {_vertices.Count}"
                    );
                }
                else
                {
                    var target = GetUploadTarget(
                        context,
                        ref _jointInfluenceBuffer,
                        ref pending.NewJointBuffer,
                        _jointInfluences.Count,
                        BufferUsageBits.Storage,
                        $"Geo_{Id}_JointInfluence"
                    );
                    pending.JointCount = _jointInfluences.Count;
                    pending.Uploads.Add((GeometryBufferType.Skin, target.UploadAsync(_jointInfluences)));
                    hasAnyUpload = true;
                }
            }
        }

        if (types.HasAllFlags(GeometryBufferType.Morph))
        {
            ClearDirty(GeometryBufferType.Morph);
            if (!TryPackMorphDeltas(out var deltas))
            {
                Disposer.DisposeAndRemove(ref _morphDeltaBuffer);
            }
            else
            {
                var target = GetUploadTarget(
                    context,
                    ref _morphDeltaBuffer,
                    ref pending.NewMorphBuffer,
                    deltas.Length,
                    BufferUsageBits.Storage,
                    $"Geo_{Id}_MorphDelta"
                );
                pending.MorphDeltaCount = deltas.Length;
                pending.MorphTargetCount = _morphTargets.Count;
                pending.Uploads.Add((GeometryBufferType.Morph, target.UploadAsync(deltas, deltas.Length)));
                hasAnyUpload = true;
            }
        }

        if (!hasAnyUpload)
        {
            // All requested buffer types had no data — apply immediately
            SetUploadedCounts(pending.VertexCount, _uploadedIndexCount);
            return ResultCode.Ok;
        }

        _pendingBufferUpdate = pending;
        return ResultCode.Ok;
    }

    /// <summary>
    /// Schedules asynchronous GPU uploads for all dirty geometry buffers and returns a <see cref="Task{ResultCode}"/>
    /// that completes — and automatically applies the new buffers — once all transfers finish.
    /// </summary>
    /// <remarks>
    /// This is the preferred entry-point for callers that want to <c>await</c> buffer upload completion.
    /// Internally it calls <see cref="ScheduleBufferUploadsInternal"/> to enqueue the GPU transfers and
    /// then awaits <see cref="WaitForPendingUploadsAsync"/> before returning.
    /// For dynamic (host-visible) geometries the method falls back to the synchronous path.
    /// </remarks>
    /// <param name="context">The graphics context used to create and manage the buffers.</param>
    /// <param name="types">A bitwise combination of <see cref="GeometryBufferType"/> values indicating which buffers to update.</param>
    /// <returns>A <see cref="Task{T}"/> whose result is a <see cref="ResultCode"/> indicating success or failure.</returns>
    public async Task<ResultCode> UpdateBuffersAsync(IContext context, GeometryBufferType types)
    {
        var scheduleResult = ScheduleBufferUploadsInternal(context, types);
        if (scheduleResult != ResultCode.Ok)
            return scheduleResult;
        return await WaitForPendingUploadsAsync();
    }

    /// <summary>
    /// Schedules asynchronous GPU uploads for all dirty geometry buffers and returns a <see cref="Task{ResultCode}"/>
    /// that completes — and automatically applies the new buffers — once all transfers finish.
    /// </summary>
    /// <param name="context">The graphics context used to create and manage the buffers.</param>
    /// <returns>A <see cref="Task{T}"/> whose result is a <see cref="ResultCode"/> indicating success or failure.</returns>
    public Task<ResultCode> UpdateBuffersAsync(IContext context)
    {
        return UpdateBuffersAsync(context, BufferDirty);
    }

    /// <summary>
    /// Returns a <see cref="Task{T}"/> that completes when the currently pending GPU upload finishes
    /// and the new buffers have been applied via <see cref="ApplyPendingBuffers"/>.
    /// </summary>
    /// <remarks>
    /// If there are no pending uploads the returned task completes immediately with <see cref="ResultCode.Ok"/>.
    /// Call this after <see cref="ScheduleBufferUploadsInternal"/> when you want to separate scheduling
    /// (done inside a lock) from awaiting (done outside the lock).
    /// </remarks>
    /// <returns>A <see cref="Task{T}"/> whose result is <see cref="ResultCode.Ok"/> on success, otherwise the
    /// error of a failed upload. The buffers that failed are marked dirty again.</returns>
    public async Task<ResultCode> WaitForPendingUploadsAsync()
    {
        var pending = _pendingBufferUpdate;
        if (pending is null)
            return ResultCode.Ok;

        await Task.WhenAll(pending.Uploads.Select(u => u.Handle.WhenCompleted));
        // The render loop may have applied it already.
        TryApply(pending);
        return pending.Result;
    }

    /// <summary>
    /// Checks if the pending async buffer update has completed, and if so, applies it.
    /// </summary>
    /// <remarks>
    /// Call this method each frame (or at a suitable point) to check if the async uploads have finished.
    /// This is a non-blocking operation.
    /// </remarks>
    /// <returns><c>true</c> if there was a pending update and it has been applied;
    /// <c>false</c> if there is no pending update or it is still in progress.</returns>
    public bool TryCompletePendingBufferUpdate()
    {
        var pending = _pendingBufferUpdate;
        return pending is not null && pending.IsCompleted && TryApply(pending);
    }

    /// <summary>
    /// Applies the pending buffer update and publishes that the geometry changed.
    /// </summary>
    /// <remarks>
    /// This method should only be called after verifying that all uploads are complete
    /// (e.g., via <see cref="TryCompletePendingBufferUpdate"/> or by awaiting the upload tasks).
    /// If called while uploads are still in progress, the buffers may contain incomplete data.
    /// </remarks>
    public void ApplyPendingBuffers()
    {
        var pending = _pendingBufferUpdate;
        if (pending is not null)
        {
            TryApply(pending);
        }
    }

    /// <summary>
    /// Finishes the given update unless another thread already did, or the buffers were released.
    /// </summary>
    private bool TryApply(PendingBufferUpdate pending)
    {
        // Another thread could start the next upload as soon as this one is taken. Without the lock, the
        // counts of the older upload could then replace the newer ones.
        lock (_bufferLock)
        {
            if (Interlocked.CompareExchange(ref _pendingBufferUpdate, null, pending) != pending)
            {
                return false;
            }

            var failed = GeometryBufferType.None;
            foreach (var (type, handle) in pending.Uploads)
            {
                if (handle.Result != ResultCode.Ok)
                {
                    failed |= type;
                    // The render loop uploads dirty buffers again
                    MarkDirty(type);
                    logger.LogError(
                        "Async buffer upload failed for Geometry {ID}: {RESULT}",
                        Id,
                        handle.Result
                    );
                }
            }

            var vertexCount = UploadedVertexCount;
            foreach (var (type, _) in pending.Uploads)
            {
                var uploaded = !failed.HasAllFlags(type);
                switch (type)
                {
                    case GeometryBufferType.Vertex:
                        vertexCount = FinishAsyncUpload(
                            ref _vertexBuffer,
                            ref pending.NewVertexBuffer,
                            uploaded,
                            pending.VertexCount,
                            vertexCount
                        );
                        break;
                    case GeometryBufferType.VertexProp:
                        _uploadedPropsCount = FinishAsyncUpload(
                            ref _vertexPropsBuffer,
                            ref pending.NewPropsBuffer,
                            uploaded,
                            pending.PropsCount,
                            _uploadedPropsCount
                        );
                        break;
                    case GeometryBufferType.VertexColor:
                        _uploadedColorCount = FinishAsyncUpload(
                            ref _vertColorsBuffer,
                            ref pending.NewColorBuffer,
                            uploaded,
                            pending.ColorCount,
                            _uploadedColorCount
                        );
                        break;
                    case GeometryBufferType.Skin:
                        _uploadedJointCount = FinishAsyncUpload(
                            ref _jointInfluenceBuffer,
                            ref pending.NewJointBuffer,
                            uploaded,
                            pending.JointCount,
                            _uploadedJointCount
                        );
                        break;
                    case GeometryBufferType.Morph:
                        FinishAsyncUpload(ref _morphDeltaBuffer, ref pending.NewMorphBuffer, uploaded, 0, 0);
                        SetUploadedMorphs(uploaded, pending.MorphDeltaCount, pending.MorphTargetCount);
                        break;
                }
            }

            // The dirty flags were cleared when the uploads were scheduled. Clearing them again here would
            // drop changes made while the uploads were in flight.
            SetUploadedCounts(vertexCount, _uploadedIndexCount);
            return true;
        }
    }

    private void PublishUpdated()
    {
        // Copies, since another thread may be removing the geometry.
        var manager = Manager;
        var handle = Handle;
        if (manager is not null && handle.Valid)
        {
            manager.PublishChange(handle.Index, GeometryChangeOp.Updated);
        }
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

    /// <summary>
    /// Holds the state for a pending async buffer upload operation.
    /// </summary>
    private sealed class PendingBufferUpdate
    {
        public readonly List<(GeometryBufferType Type, IAsyncUploadHandle Handle)> Uploads = [];

        /// <summary>
        /// The number of vertices in the vertex buffer once the uploads have succeeded.
        /// </summary>
        public int VertexCount;
        public int PropsCount;
        public int ColorCount;
        public int JointCount;
        public int MorphDeltaCount;
        public int MorphTargetCount;

        // Replace the buffers that are too small once the uploads have succeeded
        public ElementBuffer<Vector4>? NewVertexBuffer;
        public ElementBuffer<VertexProperties>? NewPropsBuffer;
        public ElementBuffer<Vector4>? NewColorBuffer;
        public ElementBuffer<GpuJointInfluence>? NewJointBuffer;
        public ElementBuffer<GpuMorphDelta>? NewMorphBuffer;

        public void DisposeNewBuffers()
        {
            Disposer.DisposeAndRemove(ref NewVertexBuffer);
            Disposer.DisposeAndRemove(ref NewPropsBuffer);
            Disposer.DisposeAndRemove(ref NewColorBuffer);
            Disposer.DisposeAndRemove(ref NewJointBuffer);
            Disposer.DisposeAndRemove(ref NewMorphBuffer);
        }

        /// <summary>
        /// Gets the first error of the completed uploads, or <see cref="ResultCode.Ok"/>.
        /// </summary>
        public ResultCode Result
        {
            get
            {
                foreach (var (_, handle) in Uploads)
                {
                    if (handle.Result != ResultCode.Ok)
                        return handle.Result;
                }
                return ResultCode.Ok;
            }
        }

        /// <summary>
        /// Gets a value indicating whether all async uploads have completed.
        /// </summary>
        public bool IsCompleted
        {
            get
            {
                foreach (var (_, handle) in Uploads)
                {
                    if (!handle.IsCompleted)
                        return false;
                }
                return true;
            }
        }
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
            _pendingBufferUpdate?.DisposeNewBuffers();
            _pendingBufferUpdate = null;
            Disposer.DisposeAndRemove(ref _vertexBuffer);
            Disposer.DisposeAndRemove(ref _vertexPropsBuffer);
            Disposer.DisposeAndRemove(ref _indexBuffer);
            Disposer.DisposeAndRemove(ref _vertColorsBuffer);
            Disposer.DisposeAndRemove(ref _jointInfluenceBuffer);
            Disposer.DisposeAndRemove(ref _morphDeltaBuffer);
            UploadedVertexCount = 0;
            _uploadedIndexCount = 0;
            _drawableIndexCount = 0;
            _uploadedPropsCount = 0;
            _uploadedColorCount = 0;
            _uploadedJointCount = 0;
            _uploadedMorphDeltaCount = 0;
            _uploadedMorphTargetCount = 0;
            _indexedVertexCount = 0;
            var manager = Manager;
            Handle = Handle<GeometryResourceType>.Null;
            Manager = null;
            // After the handle is gone, so that the draw streams see that the geometry is invalid
            manager?.NotifyElementCountChanged(this);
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
