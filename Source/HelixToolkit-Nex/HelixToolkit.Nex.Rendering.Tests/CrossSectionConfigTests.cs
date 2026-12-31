using System.Numerics;
using HelixToolkit.Nex.Rendering.Components;
using HelixToolkit.Nex.Rendering.DrawStreams;

namespace HelixToolkit.Nex.Rendering.Tests;

[TestClass]
public sealed class CrossSectionConfigTests
{
    [TestMethod]
    public void SetPlanes_NormalizesAndActivates()
    {
        var config = new CrossSectionConfig();
        Assert.IsFalse(config.IsActive);

        config.SetPlanes(new Plane(new Vector3(0, 2, 0), -4));

        Assert.IsTrue(config.IsActive);
        Assert.AreEqual(new Plane(Vector3.UnitY, -2), config.Planes[0]);
        config.Enabled = false;
        Assert.IsFalse(config.IsActive);
        config.Enabled = true;
        config.ClearPlanes();
        Assert.IsFalse(config.IsActive);
    }

    [TestMethod]
    public void SetPlanes_InvalidInput_KeepsPreviousPlanes()
    {
        var config = new CrossSectionConfig();
        var valid = new Plane(Vector3.UnitX, 1);
        config.SetPlanes(valid);

        Assert.ThrowsExactly<ArgumentException>(() => config.SetPlanes(new Plane(Vector3.UnitY, 0), default));
        Assert.ThrowsExactly<ArgumentException>(() => config.SetPlanes(new Plane(Vector3.UnitY, float.NaN)));
        Assert.ThrowsExactly<ArgumentException>(
            () => config.SetPlanes(new Plane[CrossSectionConfig.MaxPlanes + 1])
        );

        Assert.AreEqual(1, config.Planes.Length);
        Assert.AreEqual(valid, config.Planes[0]);
    }

    [TestMethod]
    public void TryGetCapPlane_OnlyAcceptsCurrentCaps()
    {
        var config = new CrossSectionConfig();
        config.SetPlanes(new Plane(Vector3.UnitX, 1), new Plane(Vector3.UnitY, 2));

        Assert.IsTrue(config.TryGetCapPlane(CrossSectionConfig.CapPrimitiveId + 1, out var plane));
        Assert.AreEqual(new Plane(Vector3.UnitY, 2), plane);
        Assert.IsFalse(config.TryGetCapPlane(CrossSectionConfig.CapPrimitiveId + 2, out _));
        Assert.IsFalse(config.TryGetCapPlane(0, out _));
    }

    [TestMethod]
    public void CapPrimitiveIds_AreNoNaN()
    {
        for (var i = 0u; i < CrossSectionConfig.MaxPlanes; ++i)
        {
            var id = CrossSectionConfig.CapPrimitiveId + i;
            Assert.AreEqual(id, id & LimitsShaderConstants.IndexCountMask);
            var packed = id << LimitsShaderConstants.PrimitiveIdShift;
            Assert.IsTrue(float.IsNormal(BitConverter.UInt32BitsToSingle(packed)));
        }
    }

    [TestMethod]
    public void MeshDrawInfo_IsClippedAndCappedByDefault()
    {
        var info = default(MeshDrawInfo);
        Assert.IsTrue(info.Clippable);
        Assert.IsTrue(info.HasCrossSectionCap);
        Assert.AreEqual(0u, info.DrawTypeBits & DrawTypeFlags.NoClip);

        info.Clippable = false;
        Assert.AreEqual(DrawTypeFlags.NoClip, info.DrawTypeBits & DrawTypeFlags.NoClip);
    }
}
