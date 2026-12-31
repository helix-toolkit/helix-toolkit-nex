using System.Numerics;
using HelixToolkit.Nex.Maths;
using HelixToolkit.Nex.Rendering.Components;
using HelixToolkit.Nex.Rendering.ComputeNodes;
using HelixToolkit.Nex.Rendering.Culling;
using HelixToolkit.Nex.Rendering.DrawStreams;
using HelixToolkit.Nex.Rendering.RenderNodes;

namespace HelixToolkit.Nex.Rendering.Tests;

/// <summary>
/// Tests for how the shadow map integrates with the render graph, culling and draw commands.
/// </summary>
[TestClass]
[TestCategory("Shadows")]
public class ShadowMapPipelineTests
{
    private static List<string> CompileOrder(params RenderNode[] nodes)
    {
        var graph = new RenderGraph();
        foreach (var node in nodes)
        {
            node.AddToGraph(graph);
        }
        graph.Compile();
        return graph.SortedPasses.Select(p => p.PassName).ToList();
    }

    private static void AssertPrecedes(List<string> order, string before, string after)
    {
        Assert.IsTrue(
            order.IndexOf(before) >= 0 && order.IndexOf(after) >= 0,
            $"Both '{before}' and '{after}' must be in the graph."
        );
        Assert.IsTrue(
            order.IndexOf(before) < order.IndexOf(after),
            $"'{before}' must run before '{after}'. Order: {string.Join(", ", order)}"
        );
    }

    [TestMethod]
    public void Graph_ShadowMapNode_RunsAfterPrepareAndSkinning_BeforeCameraCull()
    {
        // Registered in an order that would be wrong without resource edges.
        var order = CompileOrder(
            new DepthPassNode(),
            new FrustumCullNode(),
            new ShadowMapNode(),
            new SkinningNode(),
            new PrepareNode(),
            new ForwardPlusOpaqueNode()
        );

        AssertPrecedes(order, nameof(PrepareNode), nameof(ShadowMapNode));
        AssertPrecedes(order, nameof(SkinningNode), nameof(ShadowMapNode));
        AssertPrecedes(order, nameof(ShadowMapNode), nameof(FrustumCullNode));
        AssertPrecedes(order, nameof(FrustumCullNode), nameof(DepthPassNode));
        AssertPrecedes(order, nameof(ShadowMapNode), nameof(ForwardPlusOpaqueNode));
    }

    [TestMethod]
    public void Graph_PointComputeNode_RunsBeforeTheCameraPasses()
    {
        var order = CompileOrder(
            new DepthPassNode(),
            new FrustumCullNode(),
            new PointComputeNode(),
            new PrepareNode(),
            new PointRenderNode()
        );

        AssertPrecedes(order, nameof(PointComputeNode), nameof(DepthPassNode));
        AssertPrecedes(order, nameof(PointComputeNode), nameof(PointRenderNode));
    }

    [TestMethod]
    public void Graph_WithoutShadowMapNode_StillCompiles()
    {
        var order = CompileOrder(new PrepareNode(), new FrustumCullNode(), new DepthPassNode());

        AssertPrecedes(order, nameof(FrustumCullNode), nameof(DepthPassNode));
        Assert.IsFalse(order.Contains(nameof(ShadowMapNode)));
    }

    [TestMethod]
    public void MeshDrawInfo_CastShadow_SetsNoShadowCastBitOnlyWhenDisabled()
    {
        // MeshDrawInfo has an explicit constructor, so object initializers and default() skip field
        // initializers: the zero value must still cast shadows.
        Assert.IsTrue(default(MeshDrawInfo).CastShadow, "The zero value must cast shadows.");
        Assert.IsTrue(new MeshDrawInfo(null, null).CastShadow, "The constructor must cast shadows.");
        var info = new MeshDrawInfo { Hitable = true };
        Assert.IsTrue(info.CastShadow, "Meshes cast shadows by default.");
        Assert.AreEqual((uint)info.Variants, info.DrawTypeBits);

        info.CastShadow = false;
        Assert.AreEqual((uint)info.Variants | DrawTypeFlags.NoShadowCast, info.DrawTypeBits);
        Assert.AreEqual(DrawStreamVariants.Hitable, info.Variants, "CastShadow must not change the stream variant.");
    }

    [TestMethod]
    public void DrawTypeFlags_NoShadowCast_DoesNotOverlapStreamVariants()
    {
        var allVariants = (uint)(DrawStreamVariants.Dynamic | DrawStreamVariants.Instancing | DrawStreamVariants.Hitable);
        Assert.AreEqual(0u, allVariants & DrawTypeFlags.NoShadowCast);
    }

    [TestMethod]
    public void CullView_PlaneCount_IsFiveForInfiniteFarPlane_SixOtherwise()
    {
        var view = Matrix4x4.CreateLookAt(new Vector3(0, 0, 5), Vector3.Zero, Vector3.UnitY);
        var finite = new CullView(view, MatrixHelper.OrthoRHReverseZ(10, 10, 0, 50));
        Assert.AreEqual(6u, finite.PlaneCount);
        Assert.IsTrue(finite.CullingEnabled, "Culling is enabled by default.");
        Assert.IsFalse(finite.ShadowCastersOnly);

        // Reverse-Z infinite-far perspective: third column is (0, 0, 0, -1) style with M33 = 0.
        var infinite = new Matrix4x4(
            1, 0, 0, 0,
            0, 1, 0, 0,
            0, 0, 0, -1,
            0, 0, 0.1f, 0
        );
        Assert.AreEqual(5u, new CullView(Matrix4x4.Identity, infinite).PlaneCount);
    }
}
