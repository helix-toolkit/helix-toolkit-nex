using HelixToolkit.Nex.Engine.Scene;
using HelixToolkit.Nex.Rendering.SDF;

namespace HelixToolkit.Nex.Scene;

public static class Extensions
{
    /// <summary>
    /// Computes the world-space bounding box of the meshes of a node and its descendants. World
    /// transforms must be up to date.
    /// </summary>
    /// <param name="node">The root of the subtree to measure.</param>
    /// <returns>
    /// The merged bounding box, or <see cref="BoundingBox.Empty"/> if the subtree has no valid mesh.
    /// </returns>
    public static BoundingBox GetMeshBound(this Node node)
    {
        var mergedBound = BoundingBox.Empty;
        // Not recursive, because imported hierarchies can be deep.
        var pending = new Stack<Node>();
        pending.Push(node);
        while (pending.TryPop(out var current))
        {
            if (current.Children is { } children)
            {
                foreach (var child in children)
                {
                    pending.Push(child);
                }
            }
            if (!current.Entity.TryGet<MeshDrawInfo>(out var mesh) || !mesh.Valid)
            {
                continue;
            }
            var bound = mesh.Geometry!.BoundingBoxLocal.Transform(current.WorldTransform.Value);
            if (mergedBound.IsEmpty)
            {
                mergedBound = bound;
            }
            else
            {
                mergedBound.Minimum = Vector3.Min(mergedBound.Minimum, bound.Minimum);
                mergedBound.Maximum = Vector3.Max(mergedBound.Maximum, bound.Maximum);
            }
        }
        return mergedBound;
    }

    public static Node CreateNode(this World world, string name)
    {
        return new Node(world, name);
    }

    public static MeshNode CreateMeshNode(this World world, string name)
    {
        return new MeshNode(world, name);
    }

    public static MeshNode CreateMeshNode(this World world, string name, MeshDrawInfo component)
    {
        return new MeshNode(world, name, ref component);
    }

    public static PointCloudNode CreatePointCloudNode(this World world, string name)
    {
        return new PointCloudNode(world, name);
    }

    public static PointCloudNode CreatePointCloudNode(
        this World world,
        string name,
        PointDrawInfo component
    )
    {
        return new PointCloudNode(world, name, ref component);
    }

    public static LineNode CreateLineNode(this World world, string name)
    {
        return new LineNode(world, name);
    }

    public static LineNode CreateLineNode(this World world, string name, LineDrawInfo component)
    {
        return new LineNode(world, name, ref component);
    }

    public static BillboardNode CreateBillboardNode(this World world, string name)
    {
        return new BillboardNode(world, name);
    }

    public static BillboardNode CreateBillboardNode(
        this World world,
        string name,
        BillboardDrawInfo component
    )
    {
        return new BillboardNode(world, name, ref component);
    }

    public static BillboardNode CreateBillboard(
        this BillboardNode node,
        string text,
        SDFFontAtlas atlas,
        float fontSize,
        Color4 color,
        Color4? background,
        BillboardAnchor anchor = BillboardAnchor.Center,
        string materialName = "SDFFont",
        RenderSpace renderSpace = RenderSpace.Screen,
        float cullDistance = 0
    )
    {
        var comp = TextLayoutHelper.CreateTextBillboard(
            text,
            atlas,
            fontSize,
            color,
            background,
            anchor,
            materialName: materialName,
            renderSpace: renderSpace,
            cullDistance: cullDistance
        );
        node.Billboard = comp;
        return node;
    }
}
