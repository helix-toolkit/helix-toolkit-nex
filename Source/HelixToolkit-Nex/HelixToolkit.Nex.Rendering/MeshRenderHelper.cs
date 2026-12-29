using HelixToolkit.Nex.ECS;
using HelixToolkit.Nex.Scene;

namespace HelixToolkit.Nex.Rendering;

public static class MeshRenderHelper
{
    private static readonly ILogger _logger = LogManager.Create("RenderHelper");
    private const int ColorWriteIndex = 1; // Assuming the second render target (index 1) is the one used for entity ID output.

    /// <summary>
    /// Gets the index buffer a mesh draw refers to. A dynamic stream also holds static geometry with
    /// dynamic instancing, whose indices are in the shared buffer.
    /// </summary>
    public static BufferHandle GetIndexBuffer(this IRenderDataProvider data, Geometry geometry) =>
        geometry.IsDynamic ? geometry.IndexBuffer : data.StaticMeshIndexData.Buffer;

    public static uint Render(
        in RenderResources res,
        ulong fpConstAddress,
        in DrawStreamEnumerable<MeshDraw> streams,
        MaterialPassType passType
    )
    {
        if (res.RenderContext.Data is null)
            return 0;
        uint drawCount = 0;
        foreach (var stream in streams)
        {
            switch (stream.IndexBufferStrategy)
            {
                case IndexBufferStrategy.Shared:
                    drawCount += RenderStatic(in res, fpConstAddress, stream, passType);
                    break;
                case IndexBufferStrategy.PerDraw:
                    drawCount += RenderDynamic(in res, fpConstAddress, stream, passType);
                    break;
            }
        }
        return drawCount;
    }

    public static uint RenderStatic(
        in RenderResources res,
        ulong fpConstAddress,
        IDrawStream<MeshDraw> stream,
        MaterialPassType passType
    )
    {
        if (res.RenderContext.Data is null)
        {
            return 0;
        }
        if (stream.Count == 0)
        {
            return 0;
        }
        Debug.Assert(
            stream.IndexBufferStrategy == IndexBufferStrategy.Shared,
            "Static draw streams must use shared index buffer strategy."
        );
        uint drawCount = 0;
        var cmdBuf = res.CmdBuffer;
        var context = res.RenderContext;

        cmdBuf.BindIndexBuffer(context.Data.StaticMeshIndexData.Buffer, IndexFormat.UI32);
        if (!context.UseExternalPipeline)
        {
            if (res.RenderContext.PickingConfig.IsPickThroughEnabled(stream.StreamType, stream.Variants))
            {
                // If pick-through is enabled for this stream type and variant, disable color writes to the entity ID buffer to allow picking through this object.
                var value = res.Pass.ColorWrites[ColorWriteIndex];
                res.Pass.ColorWrites[ColorWriteIndex] = false;
                cmdBuf.SetColorWriteEnabled(res.Pass.ColorWrites);
                res.Pass.ColorWrites[ColorWriteIndex] = value;
            }
            else
            {
                cmdBuf.SetColorWriteEnabled(res.Pass.ColorWrites);
            }
        }
        foreach (var materialType in stream.GetMaterialTypes())
        {
            var range = stream.GetRangeByMaterial(materialType);
            if (range.Empty)
                continue;
            ulong customMaterialBufferAddress = 0;
            if (!context.UseExternalPipeline)
            {
                var mat = context.Data.GetMaterial(materialType);
                if (mat == null || !mat.Bind(cmdBuf, passType, default))
                {
                    _logger.LogError(
                        "Failed to bind material of type {MaterialType} for rendering",
                        materialType
                    );
                    continue;
                }
                if (passType == MaterialPassType.Opaque && context.CrossSection.IsActive)
                {
                    // Must match DepthPassNode: a cut without cap shows the inside of the mesh
                    cmdBuf.SetCullMode(CullMode.None);
                }
                customMaterialBufferAddress = mat.CustomBufferAddress;
            }
            cmdBuf.PushConstants(
                new MeshDrawPushConstant
                {
                    FpConstAddress = fpConstAddress,
                    CustomMaterialBufferAddress = customMaterialBufferAddress,
                    DrawCommandIdxOffset = range.Start,
                    MeshDrawBufferAddress = stream.Buffer.GpuAddress(res.RenderContext.Context),
                }
            );
            cmdBuf.DrawIndexedIndirect(
                stream.Buffer,
                range.Start * stream.Stride,
                range.Count,
                stream.Stride
            );
            drawCount += range.Count;
        }
        return drawCount;
    }

    public static uint RenderDynamic(
        in RenderResources res,
        ulong fpConstAddress,
        IDrawStream<MeshDraw> stream,
        MaterialPassType passType
    )
    {
        if (res.RenderContext.Data is null)
        {
            return 0;
        }
        if (stream.Count == 0)
        {
            return 0;
        }
        uint drawCount = 0;
        var cmdBuf = res.CmdBuffer;
        var context = res.RenderContext;
        if (!context.UseExternalPipeline)
        {
            if (res.RenderContext.PickingConfig.IsPickThroughEnabled(stream.StreamType, stream.Variants))
            {
                // If pick-through is enabled for this stream type and variant, disable color writes to the entity ID buffer to allow picking through this object.
                var value = res.Pass.ColorWrites[ColorWriteIndex];
                res.Pass.ColorWrites[ColorWriteIndex] = false;
                cmdBuf.SetColorWriteEnabled(res.Pass.ColorWrites);
                res.Pass.ColorWrites[ColorWriteIndex] = value;
            }
            else
            {
                cmdBuf.SetColorWriteEnabled(res.Pass.ColorWrites);
            }
        }
        foreach (var materialType in stream.GetMaterialTypes())
        {
            var range = stream.GetRangeByMaterial(materialType);
            if (range.Empty)
                continue;
            ulong customMaterialBufferAddress = 0;
            if (!context.UseExternalPipeline)
            {
                var mat = context.Data.GetMaterial(materialType);

                if (mat == null || !mat.Bind(cmdBuf, passType, default))
                {
                    _logger.LogError(
                        "Failed to bind material of type {MaterialType} for rendering",
                        materialType
                    );
                    continue;
                }
                if (passType == MaterialPassType.Opaque && context.CrossSection.IsActive)
                {
                    // Must match DepthPassNode: a cut without cap shows the inside of the mesh
                    cmdBuf.SetCullMode(CullMode.None);
                }
                customMaterialBufferAddress = mat.CustomBufferAddress;
            }

            for (var i = range.Start; i < range.Start + range.Count; ++i)
            {
                if (!stream.TryGetDraw((int)i, out var meshDraw))
                {
                    continue;
                }
                if (meshDraw.IndexCount == 0)
                {
                    _logger.LogError(
                        "MeshDrawData contains a draw command with zero indices at index {Id}, skipping",
                        i
                    );
                    continue;
                }
                var meshId = meshDraw.MeshId;
                var geometry = context.Data.GetGeometry(meshId);
                if (geometry is null)
                {
                    _logger.LogTrace(
                        "MeshDrawData contains invalid MeshId {MeshId} at index {Id}",
                        meshId,
                        i
                    );
                    continue;
                }

                cmdBuf.BindIndexBuffer(context.Data.GetIndexBuffer(geometry), IndexFormat.UI32);
                cmdBuf.PushConstants(
                    new MeshDrawPushConstant
                    {
                        FpConstAddress = fpConstAddress,
                        CustomMaterialBufferAddress = customMaterialBufferAddress,
                        DrawCommandIdxOffset = i,
                        MeshDrawBufferAddress = stream.Buffer.GpuAddress(res.RenderContext.Context),
                    }
                );
                cmdBuf.DrawIndexedIndirect(stream.Buffer, i * stream.Stride, 1, stream.Stride);
                drawCount++;
            }
        }
        return drawCount;
    }

    public static uint RenderEntities(
        this IEnumerable<Entity> entites,
        in RenderResources res,
        BufferHandle fpConst
    )
    {
        if (res.RenderContext.Data is null)
        {
            return 0;
        }
        var data = res.RenderContext.Data;
        var cmdBuffer = res.CmdBuffer;
        var dataStreams = data.MeshDrawStreams;
        var renderables = data.World.GetComponents<Renderable>();
        uint counter = 0;
        foreach (var entity in entites.AsValueEnumerable())
        {
            var category = (DrawStreamVariants)renderables[entity].DrawVariants;
            var type = (DrawStreamType)renderables[entity].DrawType;
            var streams = dataStreams.GetStreams(type, category);
            foreach (var stream in streams)
            {
                if (stream.StreamType != type || stream.Variants != category)
                {
                    continue;
                }
                var (meshDraw, slot) = stream.GetDraw(entity);
                if (slot < 0)
                {
                    continue;
                }

                if (stream.IndexBufferStrategy == IndexBufferStrategy.Shared)
                {
                    cmdBuffer.BindIndexBuffer(data.StaticMeshIndexData.Buffer, IndexFormat.UI32);
                }
                else
                {
                    var geom = data.GetGeometry(meshDraw.MeshId);
                    if (geom is null)
                    {
                        continue;
                    }
                    cmdBuffer.BindIndexBuffer(data.GetIndexBuffer(geom), IndexFormat.UI32);
                }

                cmdBuffer.PushConstants(
                    new MeshDrawPushConstant
                    {
                        FpConstAddress = fpConst.GpuAddress(res.RenderContext.Context),
                        DrawCommandIdxOffset = (uint)slot,
                        MeshDrawBufferAddress = stream.Buffer.GpuAddress(res.RenderContext.Context),
                    }
                );

                cmdBuffer.DrawIndexedIndirect(
                    stream.Buffer,
                    (uint)slot * stream.Stride,
                    1,
                    stream.Stride
                );
                ++counter;
            }
        }
        return counter;
    }
}
