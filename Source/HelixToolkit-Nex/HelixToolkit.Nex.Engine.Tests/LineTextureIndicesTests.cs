using HelixToolkit.Nex.ECS;
using HelixToolkit.Nex.Engine.Data;
using HelixToolkit.Nex.Geometries;
using HelixToolkit.Nex.Rendering.Components;
using HelixToolkit.Nex.Repository;
using HelixToolkit.Nex.Scene;
using HelixToolkit.Nex.Textures;

namespace HelixToolkit.Nex.Engine.Tests;

/// <summary>
/// Regression tests for bindless texture and sampler indices on rendered lines.
/// <para>
/// The line shaders and generated <c>LineDraw</c> structure already expose texture and sampler
/// fields, but the public <see cref="LineDrawInfo"/> and <see cref="LineNode"/> interfaces
/// previously offered no way to configure them. Consequently, the GPU draw record always received
/// zero for both indices.
/// </para>
/// <para>
/// These tests verify the complete configuration path from the public scene-node interface,
/// through the ECS component, into the CPU-side draw record that is uploaded to the GPU.
/// </para>
/// </summary>
[TestClass]
public sealed class LineTextureIndicesTests
{
    /// <summary>
    /// Verifies that the texture and sampler references configured through
    /// <see cref="LineNode"/> are preserved by its underlying <see cref="LineDrawInfo"/> and their
    /// bindless indices copied to the corresponding fields of the generated <c>LineDraw</c>.
    /// <para>
    /// The test uses a real <see cref="LineDrawStream"/> backed by the mock graphics context so it
    /// exercises the same draw-record construction and upload preparation path as rendering,
    /// without requiring a physical GPU.
    /// </para>
    /// </summary>
    [TestMethod]
    public void LineNode_TextureAndSampler_ArePropagatedToGpuDrawData()
    {
        using var context = new MockContext();
        Assert.AreEqual(ResultCode.Ok, context.Initialize());

        using var textures = new TextureRepository(context);
        using var samplers = new SamplerRepository(context);
        using var image = Image.New2D(4, 4, 1, Format.RGBA_UN8);
        // Extra entries make the texture and sampler indices differ, so swapping them fails the test.
        textures.GetOrCreateFromImage("unused", image, generateMipmaps: false);
        var texture = textures.GetOrCreateFromImage("line", image, generateMipmaps: false);
        samplers.GetOrCreate("unused0", SamplerStateDesc.LinearClamp);
        samplers.GetOrCreate("unused1", SamplerStateDesc.LinearRepeat);
        samplers.GetOrCreate("unused2", SamplerStateDesc.PointClamp);
        var sampler = samplers.GetOrCreate("line", SamplerStateDesc.LinearClamp);
        uint textureIndex = texture.GetHandle().Index;
        uint samplerIndex = sampler.GetHandle().Index;
        Assert.AreNotEqual(0u, textureIndex);
        Assert.AreNotEqual(0u, samplerIndex);
        Assert.AreNotEqual(textureIndex, samplerIndex);

        using World world = World.CreateWorld();
        using var geometryManager = new GeometryManager(context);
        using var drawStream = new LineDrawStream(
            context,
            world,
            DrawStreamType.Line,
            DrawStreamName.StaticHitable
        );

        var geometry = new Geometry(
            [new Vector4(0, 0, 0, 1), new Vector4(1, 0, 0, 1)],
            Topology.Line
        );
        Assert.IsTrue(geometryManager.Add(geometry).Valid);
        geometryManager.UpdateDirtyBuffers(context);

        var node = new LineNode(world, "TexturedLine")
        {
            Geometry = geometry,
            Texture = texture,
            Sampler = sampler,
        };

        var component = node.Entity.Get<LineDrawInfo>();
        Assert.AreSame(texture, component.Texture);
        Assert.AreSame(sampler, component.Sampler);

        Assert.AreEqual(ResultCode.Ok, drawStream.Initialize());
        drawStream.EntityAdded(node.Entity);
        Assert.IsTrue(drawStream.Update());

        var (draw, slotIndex) = drawStream.GetDraw(node.Entity);
        Assert.IsTrue(slotIndex >= 0);
        Assert.AreEqual(textureIndex, draw.TextureId);
        Assert.AreEqual(samplerIndex, draw.SamplerId);
    }

    /// <summary>
    /// Verifies that a new <see cref="LineNode"/> uses butt caps, miter joins and a miter limit of
    /// 4, and that cap, join and miter limit set through the node reach the generated
    /// <c>LineDraw</c> record.
    /// </summary>
    [TestMethod]
    public void LineNode_CapJoinAndMiterLimit_ArePropagatedToGpuDrawData()
    {
        using var context = new MockContext();
        Assert.AreEqual(ResultCode.Ok, context.Initialize());

        using World world = World.CreateWorld();
        using var geometryManager = new GeometryManager(context);
        using var drawStream = new LineDrawStream(
            context,
            world,
            DrawStreamType.Line,
            DrawStreamName.StaticHitable
        );

        var geometry = new Geometry(
            [
                new Vector4(0, 0, 0, 1),
                new Vector4(1, 0, 0, 1),
                new Vector4(1, 0, 0, 1),
                new Vector4(1, 1, 0, 1),
            ],
            Topology.Line
        );
        Assert.IsTrue(geometryManager.Add(geometry).Valid);
        geometryManager.UpdateDirtyBuffers(context);

        var node = new LineNode(world, "Polyline") { Geometry = geometry };
        Assert.AreEqual(LineCap.Butt, node.Cap);
        Assert.AreEqual(LineJoin.Miter, node.Join);
        Assert.AreEqual(4.0f, node.MiterLimit);

        node.Cap = LineCap.Round;
        node.Join = LineJoin.Bevel;
        node.MiterLimit = 2.5f;

        Assert.AreEqual(ResultCode.Ok, drawStream.Initialize());
        drawStream.EntityAdded(node.Entity);
        Assert.IsTrue(drawStream.Update());

        var (draw, slotIndex) = drawStream.GetDraw(node.Entity);
        Assert.IsTrue(slotIndex >= 0);
        Assert.AreEqual((uint)LineCap.Round, draw.LineCap);
        Assert.AreEqual((uint)LineJoin.Bevel, draw.LineJoin);
        Assert.AreEqual(2.5f, draw.MiterLimit);
        Assert.AreEqual(2u, draw.LineCount);
    }
}
