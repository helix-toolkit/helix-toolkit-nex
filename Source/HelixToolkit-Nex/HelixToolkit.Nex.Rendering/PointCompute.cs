using System.Runtime.InteropServices;

namespace HelixToolkit.Nex.Rendering;

/// <summary>
/// Moves and recolors the points of a point cloud on the GPU with a <see cref="PointComputeShader"/>. Assign
/// it to <see cref="Components.PointDrawInfo.Compute"/>. It owns the buffers with the resulting points and
/// must be disposed before the graphics context.
/// </summary>
/// <remarks>
/// <para>
/// The shader runs once per displayed frame, however many viewports show the points, and always starts with
/// the original points of the geometry. The number of points does not change.
/// </para>
/// <para>
/// Several point clouds can share an instance if they have the same geometry. The shader still runs only once.
/// Do not share an instance between worlds with different geometries. They would replace the buffers of each
/// other for every viewport.
/// </para>
/// <para>
/// The CPU does not know the resulting positions. Point clouds with a compute shader are therefore never
/// culled, and picking returns the right point index, but the original position.
/// </para>
/// </remarks>
public sealed class PointCompute : IDisposable
{
    private static readonly ILogger _logger = LogManager.Create<PointCompute>();

    private ElementBuffer<Vector4>? _vertexBuffer;
    private ElementBuffer<Vector4>? _colorBuffer;
    private Geometry? _geometry;
    private int _pointCount;

    // The last dispatch that was recorded
    private PointComputeDispatch _recorded;

    // To detect worlds that replace the buffers of each other
    private WeakReference<Geometry>? _previousGeometry;
    private ulong _createdFrameId;

    /// <summary>
    /// Gets or sets the shader. The original points are drawn if it does not compile.
    /// </summary>
    public PointComputeShader Shader
    {
        get;
        set => field = value ?? throw new ArgumentNullException(nameof(value));
    }

    /// <summary>Gets or sets the result of <c>getParameter(0)</c>.</summary>
    public Vector4 Parameter0 { get; set; }

    /// <summary>Gets or sets the result of <c>getParameter(1)</c>.</summary>
    public Vector4 Parameter1 { get; set; }

    /// <summary>Gets or sets the result of <c>getParameter(2)</c>.</summary>
    public Vector4 Parameter2 { get; set; }

    /// <summary>Gets or sets the result of <c>getParameter(3)</c>.</summary>
    public Vector4 Parameter3 { get; set; }

    /// <summary>
    /// Gets the buffer with the resulting positions (<c>vec4</c>), or a null buffer.
    /// </summary>
    public BufferResource VertexBuffer => _vertexBuffer?.Buffer ?? BufferResource.Null;

    /// <summary>
    /// Gets the buffer with the resulting colors (<c>vec4</c>), or a null buffer.
    /// </summary>
    public BufferResource ColorBuffer => _colorBuffer?.Buffer ?? BufferResource.Null;

    /// <summary>
    /// Gets a value indicating whether this object is disposed. Point clouds that still use it draw their
    /// original points.
    /// </summary>
    public bool IsDisposed { get; private set; }

    public PointCompute(PointComputeShader shader)
    {
        Shader = shader;
    }

    /// <summary>
    /// Gets a value indicating whether <paramref name="geometry"/> is drawn with the buffers. Otherwise its
    /// original points are drawn.
    /// </summary>
    public bool HasOutput(Geometry? geometry) =>
        geometry is not null
        && ReferenceEquals(geometry, _geometry)
        && geometry.Vertices.Count == _pointCount
        && VertexBuffer.Valid
        && ColorBuffer.Valid;

    /// <summary>
    /// Creates the buffers for a geometry and gets the work of this frame.
    /// </summary>
    /// <returns><c>false</c> if the buffers cannot be created.</returns>
    internal bool TryPrepare(
        IContext context,
        Geometry geometry,
        ComputePipelineHandle pipeline,
        in FrameInfo frame,
        float deltaTime,
        out PointComputeDispatch dispatch
    )
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        dispatch = default;
        if (!HasOutput(geometry))
        {
            if (ReferenceEquals(geometry, _geometry) && geometry.Vertices.Count == _pointCount)
            {
                return false; // Already failed. Do not try it again in every frame
            }
            DetectConflict(geometry, frame.Id);
            ReleaseOutput();
            _createdFrameId = frame.Id;
            _vertexBuffer = CreateBuffer(context, geometry.Vertices.Count, "Vert");
            _colorBuffer = CreateBuffer(context, geometry.Vertices.Count, "Color");
            _geometry = geometry;
            _pointCount = geometry.Vertices.Count;
            if (!HasOutput(geometry))
            {
                _logger.LogError(
                    "Failed to create the buffers of point compute shader '{NAME}' for {COUNT} points. The original points are drawn.",
                    Shader.Name,
                    _pointCount
                );
                Disposer.DisposeAndRemove(ref _vertexBuffer);
                Disposer.DisposeAndRemove(ref _colorBuffer);
                return false;
            }
        }
        var hasColors =
            geometry.VertexColorBuffer.Valid && geometry.VertexColors.Count >= geometry.Vertices.Count;
        dispatch = new PointComputeDispatch(
            this,
            pipeline,
            frame.Id,
            new PointComputePC
            {
                Parameter0 = Parameter0,
                Parameter1 = Parameter1,
                Parameter2 = Parameter2,
                Parameter3 = Parameter3,
                SrcVertexAddress = geometry.VertexBuffer.GpuAddress,
                SrcColorAddress = hasColors ? geometry.VertexColorBuffer.GpuAddress : 0,
                DstVertexAddress = VertexBuffer.GpuAddress,
                DstColorAddress = ColorBuffer.GpuAddress,
                PointCount = (uint)_pointCount,
                Time = (float)frame.Time.TotalSeconds,
                DeltaTime = deltaTime,
            }
        );
        return true;
    }

    /// <summary>
    /// Gets a value indicating whether point clouds of different worlds have replaced the buffers of each other.
    /// </summary>
    internal bool HasConflict { get; private set; }

    private void DetectConflict(Geometry geometry, ulong frameId)
    {
        if (_geometry is null || ReferenceEquals(geometry, _geometry))
        {
            return;
        }
        // Back to the geometry that was replaced in this or the previous frame
        if (
            !HasConflict
            && frameId - _createdFrameId <= 1
            && _previousGeometry?.TryGetTarget(out var previous) == true
            && ReferenceEquals(previous, geometry)
        )
        {
            HasConflict = true;
            _logger.LogWarning(
                "The buffers of point compute shader '{NAME}' alternate between two geometries, which is slow. Use one PointCompute for each geometry.",
                Shader.Name
            );
        }
        _previousGeometry = new WeakReference<Geometry>(_geometry);
    }

    private ElementBuffer<Vector4> CreateBuffer(IContext context, int count, string suffix) =>
        new(
            context,
            count,
            BufferUsageBits.Storage,
            hostVisible: false,
            debugName: $"PointCompute_{Shader.Name}_{suffix}"
        );

    /// <summary>
    /// Whether another viewport of this frame has already recorded the same work.
    /// </summary>
    internal bool IsRecorded(in PointComputeDispatch dispatch)
    {
        return dispatch.FrameId == _recorded.FrameId
            && dispatch.Pipeline == _recorded.Pipeline
            && MemoryMarshal
                .AsBytes(new ReadOnlySpan<PointComputePC>(in dispatch.Constants))
                .SequenceEqual(MemoryMarshal.AsBytes(new ReadOnlySpan<PointComputePC>(in _recorded.Constants)));
    }

    internal void MarkRecorded(in PointComputeDispatch dispatch)
    {
        _recorded = dispatch;
    }

    /// <summary>
    /// Forgets the recorded work, since its command buffer was discarded.
    /// </summary>
    internal void DiscardRecorded()
    {
        _recorded = default;
    }

    /// <summary>
    /// Releases the buffers, so the original points are drawn.
    /// </summary>
    internal void ReleaseOutput()
    {
        Disposer.DisposeAndRemove(ref _vertexBuffer);
        Disposer.DisposeAndRemove(ref _colorBuffer);
        _geometry = null;
        _pointCount = 0;
        _recorded = default;
    }

    public void Dispose()
    {
        ReleaseOutput();
        IsDisposed = true;
    }
}

/// <summary>
/// The work of a <see cref="PointCompute"/> in one frame.
/// </summary>
public readonly struct PointComputeDispatch(
    PointCompute compute,
    ComputePipelineHandle pipeline,
    ulong frameId,
    in PointComputePC constants
)
{
    /// <summary>The push constants for the first point.</summary>
    public readonly PointComputePC Constants = constants;

    /// <summary>Gets the owner of the output buffers.</summary>
    public PointCompute Compute { get; } = compute;

    /// <summary>Gets the pipeline of the shader.</summary>
    public ComputePipelineHandle Pipeline { get; } = pipeline;

    /// <summary>Gets the <see cref="FrameInfo.Id"/> of the displayed frame.</summary>
    public ulong FrameId { get; } = frameId;
}
