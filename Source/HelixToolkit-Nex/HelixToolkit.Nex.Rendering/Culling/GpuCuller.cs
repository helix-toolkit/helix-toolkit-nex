namespace HelixToolkit.Nex.Rendering.Culling;

/// <summary>
/// GPU frustum culling of mesh, line and point draw streams against a <see cref="CullView"/>.
/// <para>
/// Culling writes visibility in place into each stream's draw buffer: <c>instanceCount</c> of every
/// draw command, and the visible-instance index buffer of instanced draws. A stream therefore holds
/// the visibility of one view at a time. To render several views (camera, shadow cascades), cull a
/// view, draw it, and only then cull the next view, with a barrier in between (see
/// <see cref="DrawReadToCullWrite"/>).
/// </para>
/// <para>
/// Each <see cref="SetView"/> call uploads the view constants into its own slot of a ring buffer, so
/// several views can be culled in one frame without one view overwriting the constants of another
/// before the GPU reads them. The ring reuses a slot only after the submits that read it have completed
/// and grows otherwise (see <see cref="RingFixSizeBuffer{T}"/>), so any number of views per render and
/// renders per submit is safe.
/// </para>
/// </summary>
public sealed class GpuCuller : IDisposable
{
    /// <summary>
    /// Barrier to place before re-culling a stream that earlier draws in the same frame read: the
    /// indirect draw arguments and the vertex shader reads must finish before the cull overwrites them.
    /// <para>
    /// Placing it on the stream's draw buffer is enough for the instancing visible-index buffers too:
    /// the Vulkan backend emits buffer barriers as a global <c>VkMemoryBarrier2</c>, which orders the
    /// given stages' accesses to every buffer, not only the one passed.
    /// </para>
    /// </summary>
    public static readonly BarrierDescriptor DrawReadToCullWrite = new(
        PipelineStageFlags.DrawIndirect | PipelineStageFlags.VertexShader,
        PipelineStageFlags.ComputeShader,
        AccessFlags.IndirectCommandRead | AccessFlags.ShaderRead,
        AccessFlags.ShaderRead | AccessFlags.ShaderWrite
    );

    private readonly IContext _context;
    private ComputePipelineResource _meshPipeline = ComputePipelineResource.Null;
    private ComputePipelineResource _instancingPipeline = ComputePipelineResource.Null;
    private ComputePipelineResource _resetInstanceCountPipeline = ComputePipelineResource.Null;
    private ComputePipelineResource _linePipeline = ComputePipelineResource.Null;
    private ComputePipelineResource _pointPipeline = ComputePipelineResource.Null;
    private readonly RingFixSizeBuffer<CullingConstants> _constants;
    private CullingConstants _cullConst;
    private bool _disposed;

    /// <summary>
    /// Creates the culling pipelines and the view-constant ring buffer.
    /// </summary>
    /// <param name="context">The graphics context.</param>
    /// <param name="maxViewsPerFrame">
    /// The expected number of <see cref="SetView"/> calls per render, used to size the ring buffer up
    /// front. More calls are safe: the ring grows.
    /// </param>
    /// <param name="debugName">Debug label of the view-constant ring buffer.</param>
    public GpuCuller(IContext context, int maxViewsPerFrame, string debugName)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxViewsPerFrame, 1);
        _context = context;
        CreatePipelines();
        _constants = new RingFixSizeBuffer<CullingConstants>(
            context,
            (int)GraphicsSettings.MaxFrameInFlight * maxViewsPerFrame,
            debugName: debugName
        );
    }

    /// <summary>
    /// Creates the culling pipelines, and replaces the existing ones. Throws if a shader does not
    /// compile, in which case all previous pipelines stay in use.
    /// </summary>
    internal void CreatePipelines()
    {
        var created = new List<ComputePipelineResource>();
        try
        {
            Create(GpuFrustumCulling.CullMode.MultiMeshSingleInstance, "FrustumCulling");
            Create(GpuFrustumCulling.CullMode.SingleMeshInstancing, "FrustumCullingCompute");
            Create(GpuFrustumCulling.CullMode.ResetInstanceCount, "ResetDrawInstanceCount");
            Create(GpuFrustumCulling.CullMode.MultiLineSingleInstance, "LineCulling");
            Create(GpuFrustumCulling.CullMode.MultiPointSingleInstance, "PointCulling");
        }
        catch
        {
            created.ForEach(p => p.Dispose());
            throw;
        }
        Disposer.Replace(ref _meshPipeline, created[0]);
        Disposer.Replace(ref _instancingPipeline, created[1]);
        Disposer.Replace(ref _resetInstanceCountPipeline, created[2]);
        Disposer.Replace(ref _linePipeline, created[3]);
        Disposer.Replace(ref _pointPipeline, created[4]);

        void Create(GpuFrustumCulling.CullMode mode, string name) =>
            created.Add(CreatePipeline(mode, name));
    }

    /// <summary>
    /// Gets the buffer holding the constants of the current view. Add it to the dependencies of the
    /// cull dispatches so the host write is made visible to the compute shader.
    /// </summary>
    public BufferHandle ConstantsBuffer => _constants.Buffer;

    /// <summary>
    /// Uploads the culling constants of <paramref name="view"/> into the next ring slot. Every
    /// following <c>Cull</c> call tests against this view until the next <see cref="SetView"/>.
    /// </summary>
    public void SetView(RenderContext context, in CullView view)
    {
        var data = context.Data;
        var frustum = view.Frustum;
        _cullConst.CullingEnabled = view.CullingEnabled ? 1u : 0u;
        _cullConst.ShadowCastersOnly = view.ShadowCastersOnly ? 1u : 0u;
        _cullConst.ViewMatrix = view.View;
        _cullConst.ProjectionMatrix = view.Projection;
        _cullConst.ViewProjectionMatrix = view.ViewProjection;
        _cullConst.PlaneCount = view.PlaneCount;
        _cullConst.FrustumPlanes_0 = frustum.Left.ToVector4();
        _cullConst.FrustumPlanes_1 = frustum.Right.ToVector4();
        _cullConst.FrustumPlanes_2 = frustum.Top.ToVector4();
        _cullConst.FrustumPlanes_3 = frustum.Bottom.ToVector4();
        _cullConst.FrustumPlanes_4 = frustum.Near.ToVector4();
        _cullConst.FrustumPlanes_5 = frustum.Far.ToVector4();
        _cullConst.MaxDrawDistance = view.MaxDrawDistance;
        _cullConst.MinScreenSize = view.MinScreenSize;
        _cullConst.MeshInfoBufferAddress = data?.MeshInfos.GpuAddress ?? 0;
        _cullConst.NodeInfoBufferAddress = data?.NodeInfos.GpuAddress ?? 0;
        _constants.AdvanceAndUpdate(ref _cullConst);
    }

    /// <summary>
    /// Culls a mesh draw stream against the current view.
    /// </summary>
    public void Cull(
        RenderContext context,
        ICommandBuffer cmdBuffer,
        IDrawStream<MeshDraw> stream,
        Dependencies deps
    )
    {
        if (stream.Count == 0)
        {
            return;
        }
        if (stream.IsInstancing)
        {
            ResetInstanceCount(cmdBuffer, stream);
            CullInstancing(context, cmdBuffer, stream, deps);
        }
        else
        {
            CullDraws(context, cmdBuffer, stream, deps, _meshPipeline);
        }
    }

    /// <summary>
    /// Culls a line draw stream against the current view.
    /// </summary>
    public void Cull(
        RenderContext context,
        ICommandBuffer cmdBuffer,
        IDrawStream<LineDraw> stream,
        Dependencies deps
    )
    {
        if (stream.Count > 0)
        {
            CullDraws(context, cmdBuffer, stream, deps, _linePipeline);
        }
    }

    /// <summary>
    /// Culls a point draw stream against the current view.
    /// </summary>
    public void Cull(
        RenderContext context,
        ICommandBuffer cmdBuffer,
        IDrawStream<PointDraw> stream,
        Dependencies deps
    )
    {
        if (stream.Count > 0)
        {
            CullDraws(context, cmdBuffer, stream, deps, _pointPipeline);
        }
    }

    private void CullDraws<DRAW_TYPE>(
        RenderContext context,
        ICommandBuffer cmdBuffer,
        IDrawStream<DRAW_TYPE> stream,
        Dependencies deps,
        ComputePipelineResource pipeline
    )
        where DRAW_TYPE : unmanaged
    {
        cmdBuffer.BindComputePipeline(pipeline);
        cmdBuffer.PushConstants(
            new FrustumCullPC
            {
                CullingConstAddress = _constants.GpuAddress,
                InstanceCount = stream.Count,
                MeshDrawIdxOffset = 0,
                MeshDrawBufferAddress = stream.Buffer.GpuAddress(_context),
            }
        );
        // One thread per draw command.
        cmdBuffer.DispatchThreadGroups(
            new Dimensions(GpuFrustumCulling.GetGroupSize(stream.Count), 1, 1),
            deps
        );
        // Mark dirty so the next consumer emits a barrier for the updated visibility.
        context.Context.MarkDirty(stream.Buffer);
    }

    private void ResetInstanceCount(ICommandBuffer cmdBuffer, IDrawStream<MeshDraw> stream)
    {
        // Instanced draws accumulate visible instances atomically, so the count restarts at 0.
        cmdBuffer.BindComputePipeline(_resetInstanceCountPipeline);
        cmdBuffer.PushConstants(
            new ResetMeshDrawInstanceCountPC
            {
                MeshDrawBufferAddress = stream.Buffer.GpuAddress(_context),
                MeshDrawCount = stream.Count,
                MeshDrawOffset = 0,
            }
        );
        cmdBuffer.DispatchThreadGroups(
            new Dimensions(GpuFrustumCulling.GetGroupSize(stream.Count), 1, 1),
            Dependencies.Empty
        );
        // The reset must complete before culling accumulates into the counts.
        stream.Barrier(cmdBuffer, BarrierPreset.ComputeWriteToShaderRW, force: true);
    }

    private void CullInstancing(
        RenderContext context,
        ICommandBuffer cmdBuffer,
        IDrawStream<MeshDraw> stream,
        Dependencies deps
    )
    {
        var pc = new FrustumCullInstancingPC()
        {
            CullingConstAddress = _constants.GpuAddress,
            MeshDrawBufferAddress = stream.Buffer.GpuAddress(_context),
        };
        cmdBuffer.BindComputePipeline(_instancingPipeline);
        foreach (var matId in stream.GetMaterialTypes())
        {
            var subRange = stream.GetRangeByMaterial(matId);
            for (var i = subRange.Start; i < subRange.End; ++i)
            {
                pc.DrawCommandIdx = i;
                pc.InstanceCount = stream.TryGetDraw((int)i, out var draw) ? draw.InstanceCount : 0;
                if (pc.InstanceCount == 0)
                {
                    continue;
                }
                cmdBuffer.PushConstants(pc);
                // One thread per instance.
                cmdBuffer.DispatchThreadGroups(
                    new Dimensions(GpuFrustumCulling.GetGroupSize((uint)pc.InstanceCount), 1, 1),
                    deps
                );
            }
        }
        context.Context.MarkDirty(stream.Buffer);
    }

    private ComputePipelineResource CreatePipeline(GpuFrustumCulling.CullMode mode, string debugName)
    {
        var shader = GpuFrustumCulling.GenerateComputeShader(mode);
        using var module = _context.CreateShaderModuleGlsl(shader, ShaderStage.Compute, debugName);
        if (!module.Valid)
        {
            throw new InvalidOperationException($"Failed to compile compute shader '{debugName}'.");
        }
        var pipeline = _context.CreateComputePipeline(
            new ComputePipelineDesc { ComputeShader = module }
        );
        Debug.Assert(pipeline.Valid, $"Failed to create culling pipeline '{debugName}'.");
        return pipeline;
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _constants.Dispose();
        _meshPipeline.Dispose();
        _instancingPipeline.Dispose();
        _resetInstanceCountPipeline.Dispose();
        _linePipeline.Dispose();
        _pointPipeline.Dispose();
    }
}
