using HelixToolkit.Nex.Rendering.Components;
using HelixToolkit.Nex.Rendering.DrawStreams;

namespace HelixToolkit.Nex.Engine.Data;

internal sealed class LineDrawStream : DrawStreamBase<LineDraw, LineDrawInfo>
{
    private static readonly ILogger _logger = LogManager.Create<LineDrawStream>();

    public override uint Stride => LineDraw.SizeInBytes;

    public LineDrawStream(
        IContext context,
        World world,
        DrawStreamType type,
        DrawStreamName name,
        IResourceManager? resourceManager = null
    )
        : base(context, world, type, name, _logger, resourceManager)
    { }

    protected override LineDraw CreateDrawInfo(Entity entity)
    {
        ref var lineComp = ref _components[entity];
        if (!lineComp.Valid)
            return default;

        ref var renderable = ref _renderables[entity];
        var lineCount = GetElementCount(ref lineComp);
        return new LineDraw
        {
            MeshId = lineComp.Geometry!.Id,
            MaterialType = GetActualMaterialTypeId(ref lineComp),
            NodeInfoIndex = (uint)renderable.GPUIndex,
            EntityId = (uint)entity.Id,
            InstanceCount = lineCount,
            Cullable = lineComp.Cullable ? 1u : 0u,
            VertexCount = 4,
            LineCount = lineCount,
            LineColor = lineComp.LineColor.EncodeToUInt(),
            // Line width, sourced from the per-entity LineDrawInfo.LineThickness, interpreted
            // according to LineDrawInfo.RenderSpace. The vertex shader resolves it to a
            // screen-space pixel width and clamps it to [1,64] (Req 2.3).
            LineWidth = lineComp.LineThickness,
            DrawType = (uint)lineComp.Variants,
            TextureId = lineComp.Texture,
            SamplerId = lineComp.Sampler,
            RenderSpace = (uint)lineComp.RenderSpace,
            LineCap = (uint)lineComp.Cap,
            LineJoin = (uint)lineComp.Join,
            MiterLimit = lineComp.MiterLimit,
        };
    }

    protected override uint GetEntityId(ref LineDraw draw)
    {
        return draw.EntityId;
    }

    protected override uint GetCurrentMaterialTypeId(ref LineDraw draw)
    {
        return draw.MaterialType;
    }

    protected override uint GetActualMaterialTypeId(ref LineDrawInfo comp)
    {
        return LineMaterialRegistry.TryGetByName(comp.LineMaterialTypeName, out var matReg)
            ? matReg!.TypeId
            : 0; // Fallback to a default material if the specified one is not found.
    }

    protected override uint GetMeshId(ref LineDraw draw)
    {
        return draw.MeshId;
    }

    protected override DrawStreamVariants GetVariant(ref LineDrawInfo comp)
    {
        return comp.Variants;
    }

    protected override bool IsValid(ref LineDrawInfo comp)
    {
        return comp.Valid;
    }

    protected override Geometry? GetGeometry(ref LineDrawInfo comp)
    {
        return comp.Geometry;
    }

    protected override uint GetElementCount(ref LineDraw draw)
    {
        return draw.LineCount;
    }

    protected override uint GetElementCount(ref LineDrawInfo comp)
    {
        return (uint)comp.Geometry!.UploadedVertexCount / 2;
    }

    protected override uint GetDrawCommandSize()
    {
        return LineDraw.SizeInBytes;
    }

    protected override void SortByMeshId()
    {
        Parallel.ForEach(
            DrawsByMaterial.Where(x => x.Value.Count > 1),
            kv =>
            {
                if (kv.Value.Count <= 1)
                    return;
                var arr = kv.Value.GetInternalArray();
                Array.Sort(
                    arr,
                    0,
                    kv.Value.Count,
                    Comparer<LineDraw>.Create((a, b) => a.MeshId.CompareTo(b.MeshId))
                );
            }
        );
    }
}
