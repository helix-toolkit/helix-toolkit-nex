namespace HelixToolkit.Nex.Rendering.ComputeNodes;

/// <summary>
/// Runs the compute shaders of all point clouds with a <see cref="PointCompute"/> ahead of rendering.
/// </summary>
public sealed class PointComputeNode : ComputeNode
{
    /// <summary>
    /// Reads by earlier viewports and frames must finish before the points are overwritten.
    /// </summary>
    private static readonly BarrierDescriptor ReadToComputeWrite = new(
        PipelineStageFlags.ComputeShader | PipelineStageFlags.VertexShader,
        PipelineStageFlags.ComputeShader,
        AccessFlags.ShaderRead,
        AccessFlags.ShaderWrite
    );

    private readonly FastList<BufferHandle> _outputBuffers = [];

    public override string Name => nameof(PointComputeNode);

    public override Color4 DebugColor => Color.DarkOrange;

    protected override bool OnSetup() => Context is not null;

    protected override bool CanRender(in RenderResources res)
    {
        return res.RenderContext.Data?.PointComputeData is { Dispatches.Length: > 0 };
    }

    protected override void OnSetupRender(in RenderResources res) { }

    protected override void OnRender(in RenderResources res)
    {
        var dispatches = res.RenderContext.Data!.PointComputeData!.Dispatches;
        var cmdBuf = res.CmdBuffer;

        _outputBuffers.Clear();
        foreach (ref readonly var dispatch in dispatches)
        {
            _outputBuffers.Add(dispatch.Compute.VertexBuffer);
            _outputBuffers.Add(dispatch.Compute.ColorBuffer);
        }
        var outputs = _outputBuffers.GetInternalArray().AsSpan(0, _outputBuffers.Count);
        cmdBuf.Barrier(outputs, ReadToComputeWrite, force: true);

        foreach (ref readonly var dispatch in dispatches)
        {
            cmdBuf.BindComputePipeline(dispatch.Pipeline);
            var constants = dispatch.Constants;
            var remaining = constants.PointCount;
            while (remaining > 0)
            {
                var count = Math.Min(remaining, GpuPointCompute.MaxPointsPerDispatch);
                cmdBuf.PushConstants(constants);
                cmdBuf.DispatchThreadGroups(
                    new Dimensions(GpuPointCompute.GetGroupSize(count), 1, 1),
                    Dependencies.Empty
                );
                constants.FirstPoint += count;
                remaining -= count;
            }
            dispatch.Compute.MarkRecorded(in dispatch);
        }

        cmdBuf.Barrier(outputs, BarrierPreset.ComputeWriteToShaderRW, force: true);
    }

    public override void AddToGraph(RenderGraph graph)
    {
        graph.AddPass(
            RenderStage.Prepare,
            nameof(PointComputeNode),
            inputs: [],
            outputs: [new(SystemBufferNames.BufferComputedPoints, ResourceType.Buffer)]
        );
    }
}
