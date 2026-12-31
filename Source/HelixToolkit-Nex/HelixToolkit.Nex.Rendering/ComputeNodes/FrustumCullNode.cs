using HelixToolkit.Nex.Rendering.Culling;

namespace HelixToolkit.Nex.Rendering.ComputeNodes;

/// <summary>
/// Culls all mesh, line and point draw streams against the camera frustum on the GPU.
/// <para>
/// Runs in <see cref="RenderStage.Prepare"/> after <see cref="RenderNodes.ShadowMapNode"/> (when
/// present): both write visibility into the same draw buffers, so the camera cull must be the last
/// writer before the depth pre-pass and the main passes.
/// </para>
/// </summary>
public sealed class FrustumCullNode : ComputeNode
{
    private GpuCuller? _culler;

    public override string Name => nameof(FrustumCullNode);

    public override Color4 DebugColor => Color.BurlyWood;

    /// <summary>
    /// Gets or sets the maximum distance, in world units, at which objects are rendered.
    /// </summary>
    public float MaxDrawDistance { get; set; } = 0;

    /// <summary>
    /// Minimum screen size (in percentage of screen height) for an object to be rendered. Objects smaller than this threshold will be culled.
    /// </summary>
    public float MinScreenSize { get; set; } = 0.002f;

    protected override bool OnSetup()
    {
        if (Context is null)
        {
            throw new InvalidOperationException("Context is null, cannot create culling pipelines.");
        }
        _culler = new GpuCuller(Context, maxViewsPerFrame: 1, debugName: "CullConst");
        return true;
    }

    /// <inheritdoc />
    protected override bool OnReloadShaders()
    {
        _culler?.CreatePipelines();
        return true;
    }

    protected override void OnTeardown()
    {
        Disposer.DisposeAndRemove(ref _culler);
        base.OnTeardown();
    }

    protected override bool CanRender(in RenderResources res)
    {
        if (res.RenderContext.Data is null)
        {
            return false;
        }
        return true;
    }

    protected override void OnSetupRender(in RenderResources res)
    {
        res.Deps.PushBuffer(res.Buffers[SystemBufferNames.BufferMeshInfo]);
        res.Deps.PushBuffer(res.Buffers[SystemBufferNames.BufferNodeInfo]);
    }

    protected override void OnRender(in RenderResources res)
    {
        var context = res.RenderContext;
        var view = CullView.FromCamera(context) with
        {
            CullingEnabled = Enabled,
            MaxDrawDistance = MaxDrawDistance,
            MinScreenSize = MinScreenSize,
        };
        _culler!.SetView(context, view);
        res.Deps.PushBuffer(_culler.ConstantsBuffer);

        // Another render context recorded into the same command buffer may still be reading each
        // stream's visibility (indirect args, visible-instance indices): wait for those reads before
        // this cull rewrites them. The dependency barriers only cover host and compute writes.
        foreach (var stream in context.Data!.MeshDrawStreams.AllStreams)
        {
            if (stream.Count == 0)
            {
                continue;
            }
            res.CmdBuffer.Barrier(stream.Buffer, GpuCuller.DrawReadToCullWrite, force: true);
            using var _ = res.Deps.PushBufferScoped(stream.Buffer);
            _culler.Cull(context, res.CmdBuffer, stream, res.Deps);
        }

        foreach (var stream in context.Data.LineDrawStreams.AllStreams)
        {
            if (stream.Count == 0)
            {
                continue;
            }
            res.CmdBuffer.Barrier(stream.Buffer, GpuCuller.DrawReadToCullWrite, force: true);
            using var _ = res.Deps.PushBufferScoped(stream.Buffer);
            _culler.Cull(context, res.CmdBuffer, stream, res.Deps);
        }

        foreach (var stream in context.Data.PointDrawStreams.AllStreams)
        {
            if (stream.Count == 0)
            {
                continue;
            }
            res.CmdBuffer.Barrier(stream.Buffer, GpuCuller.DrawReadToCullWrite, force: true);
            using var _ = res.Deps.PushBufferScoped(stream.Buffer);
            _culler.Cull(context, res.CmdBuffer, stream, res.Deps);
        }
    }

    public override void AddToGraph(RenderGraph graph)
    {
        graph.AddPass(
            RenderStage.Prepare,
            nameof(FrustumCullNode),
            inputs:
            [
                new(SystemBufferNames.BufferMeshInfo, ResourceType.Buffer),
                // Produced by ShadowMapNode when it is in the graph, so the camera cull runs after
                // the shadow culls. Without a producer it is treated as external and adds no edge.
                new(SystemBufferNames.BufferShadowCullPlaceholder, ResourceType.Buffer),
            ],
            outputs: [new(SystemBufferNames.BufferMeshDrawPlaceholder, ResourceType.Buffer)]
        );
    }
}
