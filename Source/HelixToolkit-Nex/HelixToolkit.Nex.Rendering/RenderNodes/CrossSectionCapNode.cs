using HelixToolkit.Nex.ECS;
using HelixToolkit.Nex.Rendering.Components;
using HelixToolkit.Nex.Scene;

namespace HelixToolkit.Nex.Rendering.RenderNodes;

/// <summary>
/// Fills the surfaces where the planes of <see cref="RenderContext.CrossSection"/> cut opaque meshes.
/// <para>
/// For each plane facing the camera and each mesh it cuts, the node counts the remaining back faces minus
/// front faces per pixel in the stencil buffer. The count is not 0 where the view ray enters the mesh
/// through the plane. There, a quad in the plane is drawn with color, depth and entity id. It runs before
/// the light culling and the opaque pass, so the caps hide what is behind them.
/// Where closed meshes overlap, their caps have the same depth, so it is not defined which one is visible.
/// </para>
/// </summary>
public sealed class CrossSectionCapNode : RenderNode
{
    private static readonly ILogger _logger = LogManager.Create<CrossSectionCapNode>();

    /// <param name="HalfExtentX">Half edge of the box in world space, like Y and Z.</param>
    private readonly record struct CapEntry(
        IDrawStream<MeshDraw> Stream,
        uint Slot,
        BufferHandle IndexBuffer,
        uint MaterialId,
        uint NodeInfoIndex,
        bool Hitable,
        bool HasBounds,
        Vector3 Center,
        Vector3 HalfExtentX,
        Vector3 HalfExtentY,
        Vector3 HalfExtentZ
    );

    private readonly List<CapEntry> _entries = [];
    private RenderPipelineResource _countPipeline = RenderPipelineResource.Null;
    private RenderPipelineResource _resetPipeline = RenderPipelineResource.Null;
    private RenderPipelineResource _fillPipeline = RenderPipelineResource.Null;

    public override string Name => nameof(CrossSectionCapNode);

    public override Color4 DebugColor => Color.Orange;

    /// <inheritdoc/>
    public override bool RequiresStencil => true;

    protected override bool OnSetup() => CreatePipelines();

    /// <inheritdoc/>
    protected override bool OnReloadShaders() => CreatePipelines();

    protected override void OnTeardown()
    {
        _countPipeline.Dispose();
        _resetPipeline.Dispose();
        _fillPipeline.Dispose();
        _entries.Clear();
        base.OnTeardown();
    }

    protected override bool CanRender(in RenderResources res)
    {
        _entries.Clear();
        var context = res.RenderContext;
        if (
            context.Data is null
            || !context.CrossSection.IsActive
            || !context.CrossSection.ShowCaps
            || context.RenderParams.EnableGlobalWireframe
        )
        {
            return false;
        }
        GatherEntries(context.Data);
        return _entries.Count > 0;
    }

    private void GatherEntries(IRenderDataProvider data)
    {
        foreach (var entity in data.World.GetComponentEntities<MeshDrawInfo>())
        {
            if (!entity.Has<Renderable>() || !entity.Has<WorldTransform>())
            {
                continue;
            }
            ref var renderable = ref entity.Get<Renderable>();
            ref var mesh = ref entity.Get<MeshDrawInfo>();
            if (
                renderable.GPUIndex < 0
                || renderable.DrawType != (int)DrawStreamType.Opaque
                || !mesh.Clippable
                || !mesh.HasCrossSectionCap
                || !mesh.Valid
            )
            {
                continue;
            }

            var variants = (DrawStreamVariants)renderable.DrawVariants;
            foreach (var stream in data.MeshDrawStreams.GetStreams(DrawStreamType.Opaque, variants))
            {
                if (stream.Variants != variants)
                {
                    continue;
                }
                var (draw, slot) = stream.GetDraw(entity);
                if (slot < 0)
                {
                    continue;
                }
                var box = mesh.Geometry!.BoundingBoxLocal;
                var half = (box.Maximum - box.Minimum) * 0.5f;
                ref var transform = ref entity.Get<WorldTransform>();
                _entries.Add(
                    new CapEntry(
                        stream,
                        (uint)slot,
                        stream.IndexBufferStrategy == IndexBufferStrategy.Shared
                            ? data.StaticMeshIndexData.Buffer
                            : data.GetIndexBuffer(mesh.Geometry),
                        draw.MaterialId,
                        draw.NodeInfoIndex,
                        mesh.Hitable,
                        // The box does not cover instances and moved vertices
                        mesh.Instancing is null
                            && !mesh.IsDeformed
                            && !IsDisplaced(mesh.MaterialProperties!)
                            && box.Minimum != box.Maximum,
                        Vector3.Transform((box.Maximum + box.Minimum) * 0.5f, transform.Value),
                        Vector3.TransformNormal(new Vector3(half.X, 0, 0), transform.Value),
                        Vector3.TransformNormal(new Vector3(0, half.Y, 0), transform.Value),
                        Vector3.TransformNormal(new Vector3(0, 0, half.Z), transform.Value)
                    )
                );
                break;
            }
        }
    }

    private static bool IsDisplaced(PBRMaterialProperties material)
    {
        ref var properties = ref material.Properties;
        return properties.DisplaceTexIndex != 0
            && properties.DisplaceSamplerIndex != 0
            && properties.DisplaceScale != 0;
    }

    protected override void OnSetupRender(in RenderResources res)
    {
        res.Framebuf.Colors[0].Texture = res.Textures[SystemBufferNames.TextureColorF16Target];
        res.Pass.Colors[0].LoadOp = LoadOp.Load;
        res.Pass.Colors[0].StoreOp = StoreOp.Store;
        res.Framebuf.Colors[1].Texture = res.Textures[SystemBufferNames.TextureEntityId];
        res.Pass.Colors[1].LoadOp = LoadOp.Load;
        res.Pass.Colors[1].StoreOp = StoreOp.Store;
        res.Framebuf.DepthStencil.Texture = res.Textures[SystemBufferNames.TextureDepthF32];
        res.Pass.Depth.LoadOp = LoadOp.Load;
        res.Pass.Depth.StoreOp = StoreOp.Store;
        res.Pass.Stencil.LoadOp = LoadOp.Clear;
        res.Pass.Stencil.StoreOp = StoreOp.Store;
        res.Deps.PushBuffer(res.Buffers[SystemBufferNames.BufferPBRProperties]);
        res.Deps.PushBuffer(res.Buffers[SystemBufferNames.BufferForwardPlusConstants]);

        foreach (
            var stream in res.RenderContext.Data!.MeshDrawStreams.GetStreams(DrawStreamType.Opaque)
        )
        {
            stream.Barrier(res.CmdBuffer);
        }
    }

    protected override void OnRender(in RenderResources res)
    {
        var context = res.RenderContext;
        var config = context.CrossSection;
        var camera = context.CameraParams;
        var fpConstAddress = res.Buffers[SystemBufferNames.BufferForwardPlusConstants]
            .GpuAddress(context.Context);
        var isOrthographic = MathUtil.IsZero(camera.Projection.M34);
        var viewDirection = -Vector3.Normalize(new Vector3(camera.InvView.M31, camera.InvView.M32, camera.InvView.M33));
        var viewRange = GetViewRange(in camera);
        var fill = new CrossSectionCapPushConstant
        {
            FpConstAddress = fpConstAddress,
            Color = config.CapColor is { } c ? new Vector4(c.Red, c.Green, c.Blue, 1) : Vector4.Zero,
            HatchColor = new Vector3(
                config.HatchColor.Red,
                config.HatchColor.Green,
                config.HatchColor.Blue
            ),
            HatchSpacing = MathF.Max(config.HatchSpacing, 0),
            HatchWidth = config.HatchWidth,
        };

        var planes = config.Planes;
        for (var i = 0; i < planes.Length; ++i)
        {
            ref readonly var plane = ref planes[i];
            var cameraDistance = Plane.DotCoordinate(plane, camera.Position);
            var facesCamera = isOrthographic
                ? Vector3.Dot(plane.Normal, viewDirection) > 0
                : cameraDistance < 0;
            if (!facesCamera)
            {
                continue; // The cut surface is only visible from the side that is cut away
            }
            fill.PlaneIndex = (uint)i;
            foreach (var entry in _entries)
            {
                if (entry.HasBounds)
                {
                    var distance = Plane.DotCoordinate(plane, entry.Center);
                    var reach =
                        MathF.Abs(Vector3.Dot(plane.Normal, entry.HalfExtentX))
                        + MathF.Abs(Vector3.Dot(plane.Normal, entry.HalfExtentY))
                        + MathF.Abs(Vector3.Dot(plane.Normal, entry.HalfExtentZ));
                    if (MathF.Abs(distance) > reach)
                    {
                        continue;
                    }
                    fill.Center = entry.Center - plane.Normal * distance;
                    fill.HalfSize =
                        entry.HalfExtentX.Length()
                        + entry.HalfExtentY.Length()
                        + entry.HalfExtentZ.Length();
                }
                else
                {
                    // Cover everything the camera can see
                    fill.Center = camera.Position - plane.Normal * cameraDistance;
                    fill.HalfSize = viewRange;
                }
                fill.MaterialId = entry.MaterialId;
                fill.NodeInfoIndex = entry.NodeInfoIndex;
                fill.Hitable = entry.Hitable ? 1u : 0u;

                res.CmdBuffer.BindDepthState(DepthState.Disabled);
                DrawMesh(in res, in entry, _countPipeline, fpConstAddress, i);

                res.CmdBuffer.BindRenderPipeline(_fillPipeline);
                res.CmdBuffer.BindDepthState(DepthState.DefaultReversedZ);
                res.CmdBuffer.PushConstants(fill);
                res.CmdBuffer.Draw(4);

                // Resetting with the quad would miss pixels of meshes that are not closed, and those
                // where the quad is cut by another plane or the near plane
                res.CmdBuffer.BindDepthState(DepthState.Disabled);
                DrawMesh(in res, in entry, _resetPipeline, fpConstAddress, i);
                context.Statistics.DrawCalls += 3;
            }
        }
    }

    /// <summary>
    /// Gets a distance from the camera that no visible point exceeds. With an infinite far plane, it is
    /// where the reversed-Z depth is almost 0.
    /// </summary>
    private static float GetViewRange(in CameraParams camera)
    {
        const float InfiniteRangeFactor = 1e6f;
        // Then the far corners are at infinity. This must be an exact check: M33 is near / (far - near),
        // which is below any usual tolerance for a distant but finite far plane.
        var isInfinite = camera.Projection.M33 is 0f;
        var range = 0f;
        for (var i = 0; i < 8; ++i)
        {
            var depth = i >> 2; // 1 is the near plane
            if (isInfinite && depth == 0)
            {
                continue;
            }
            var corner = Vector4.Transform(
                new Vector4((i & 1) * 2f - 1f, (i & 2) - 1f, depth, 1f),
                camera.InvViewProjection
            );
            range = MathF.Max(
                range,
                Vector3.Distance(new Vector3(corner.X, corner.Y, corner.Z) / corner.W, camera.Position)
            );
        }
        return isInfinite ? range * InfiniteRangeFactor : range;
    }

    private static void DrawMesh(
        in RenderResources res,
        in CapEntry entry,
        RenderPipelineResource pipeline,
        ulong fpConstAddress,
        int planeIndex
    )
    {
        var cmd = res.CmdBuffer;
        cmd.BindRenderPipeline(pipeline);
        cmd.BindIndexBuffer(entry.IndexBuffer, IndexFormat.UI32);
        cmd.PushConstants(
            new MeshDrawPushConstant
            {
                FpConstAddress = fpConstAddress,
                DrawCommandIdxOffset = entry.Slot,
                MeshDrawBufferAddress = entry.Stream.Buffer.GpuAddress(res.RenderContext.Context),
                ClipDisableMask = ~(1u << planeIndex),
            }
        );
        cmd.DrawIndexedIndirect(
            entry.Stream.Buffer,
            entry.Slot * entry.Stream.Stride,
            1,
            entry.Stream.Stride
        );
    }

    private bool CreatePipelines()
    {
        var compiler = new ShaderCompiler();
        var meshVs = compiler.CompileVertexShader(
            GlslUtils.GetEmbeddedGlslShader("Vert.vsMainTemplate")
        );
        var capVs = compiler.CompileVertexShader(
            GlslUtils.GetEmbeddedGlslShader("Vert.vsCrossSectionCap")
        );
        var capFs = compiler.CompileFragmentShader(
            GlslUtils.GetEmbeddedGlslShader("Frag.psCrossSectionCap")
        );
        foreach (var result in (ReadOnlySpan<ShaderBuildResult>)[meshVs, capVs, capFs])
        {
            if (!result.Success || result.Source is null)
            {
                _logger.LogError(
                    "Failed to compile cross-section shader: {ERRORS}",
                    string.Join("\n", result.Errors)
                );
                return false;
            }
        }

        var shaders = Renderer!.ShaderRepository;
        using var meshModule = shaders.GetOrCreateFromGlsl(
            ShaderStage.Vertex,
            meshVs.Source!,
            [
                new ShaderDefine(BuildFlags.EXCLUDE_MESH_PROPS),
                new ShaderDefine(BuildFlags.DEPTH_PREPASS),
            ],
            "CrossSectionCount_VS"
        );
        using var capVsModule = shaders.GetOrCreateFromGlsl(
            ShaderStage.Vertex,
            capVs.Source!,
            [],
            "CrossSectionCap_VS"
        );
        using var capFsModule = shaders.GetOrCreateFromGlsl(
            ShaderStage.Fragment,
            capFs.Source!,
            [],
            "CrossSectionCap_FS"
        );

        var countDesc = CreateDesc("CrossSectionCount", ColorWriteMask.None);
        countDesc.VertexShader = meshModule;
        // The count needs all faces, also those beyond the far plane
        countDesc.DepthClampEnabled = true;
        countDesc.BackFaceStencil = new StencilState { DepthStencilPassOp = StencilOp.IncrementWrap };
        countDesc.FrontFaceStencil = new StencilState { DepthStencilPassOp = StencilOp.DecrementWrap };

        var resetDesc = CreateDesc("CrossSectionReset", ColorWriteMask.None);
        resetDesc.VertexShader = meshModule;
        resetDesc.DepthClampEnabled = true;
        resetDesc.BackFaceStencil = resetDesc.FrontFaceStencil = new StencilState
        {
            DepthStencilPassOp = StencilOp.Zero,
        };

        var fillDesc = CreateDesc("CrossSectionFill", ColorWriteMask.All);
        fillDesc.VertexShader = capVsModule;
        fillDesc.FragmentShader = capFsModule;
        fillDesc.Topology = Topology.TriangleStrip;
        fillDesc.BackFaceStencil = fillDesc.FrontFaceStencil = new StencilState
        {
            StencilCompareOp = CompareOp.NotEqual,
        };

        var count = Context!.CreateRenderPipeline(countDesc);
        var reset = Context!.CreateRenderPipeline(resetDesc);
        var fill = Context!.CreateRenderPipeline(fillDesc);
        if (!count.Valid || !reset.Valid || !fill.Valid)
        {
            count.Dispose();
            reset.Dispose();
            fill.Dispose();
            return false;
        }
        Disposer.Replace(ref _countPipeline, count);
        Disposer.Replace(ref _resetPipeline, reset);
        Disposer.Replace(ref _fillPipeline, fill);
        return true;
    }

    private RenderPipelineDesc CreateDesc(string name, ColorWriteMask writeMask)
    {
        var formats = Renderer!.RenderTargetFormats;
        var desc = new RenderPipelineDesc
        {
            DebugName = name,
            CullMode = CullMode.None,
            FrontFaceWinding = WindingMode.CCW,
            Topology = Topology.Triangle,
            DepthFormat = formats.DepthFormat,
            StencilFormat = formats.StencilFormat,
        };
        desc.Colors[0].Format = GraphicsSettings.IntermediateTargetFormat;
        desc.Colors[0].WriteMask = writeMask;
        desc.Colors[1].Format = GraphicsSettings.MeshIdTexFormat;
        desc.Colors[1].WriteMask = writeMask;
        return desc;
    }

    public override void AddToGraph(RenderGraph graph)
    {
        graph.AddPass(
            RenderStage.Prepare,
            nameof(CrossSectionCapNode),
            inputs:
            [
                new(SystemBufferNames.BufferMeshDrawPlaceholder, ResourceType.Buffer),
                new(SystemBufferNames.BufferPBRProperties, ResourceType.Buffer),
                new(SystemBufferNames.BufferForwardPlusConstants, ResourceType.Buffer),
            ],
            // As a producer of the depth buffer it runs before the light culling
            outputs:
            [
                new(SystemBufferNames.TextureDepthF32, ResourceType.Texture),
                new(SystemBufferNames.TextureColorF16Target, ResourceType.Texture),
                new(SystemBufferNames.TextureEntityId, ResourceType.Texture),
            ],
            after: [nameof(DepthPassNode)]
        );
    }
}
