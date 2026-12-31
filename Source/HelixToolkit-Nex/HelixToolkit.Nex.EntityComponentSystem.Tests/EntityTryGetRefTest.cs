namespace HelixToolkit.Nex.ECS.Tests;

[TestClass]
public class EntityTryGetRefTest
{
    private struct Tag { }

    [TestMethod]
    public void TryGetRef_ReturnsReferenceIntoStorage()
    {
        using var world = World.CreateWorld();
        var entity = world.CreateEntity();
        entity.Set(new Health { Value = 1 });

        ref var health = ref entity.TryGetRef<Health>(out var exists);
        Assert.IsTrue(exists);
        health.Value = 5;

        Assert.AreEqual(5, entity.Get<Health>().Value);
    }

    [TestMethod]
    public void TryGet_ReturnsCopy()
    {
        using var world = World.CreateWorld();
        var entity = world.CreateEntity();
        entity.Set(new Mileage { Value = 1 });

        Assert.IsTrue(entity.TryGet<Mileage>(out var mileage));
        mileage.Value = 5;

        Assert.AreEqual(1, entity.Get<Mileage>().Value);
    }

    [TestMethod]
    public void TryGetRef_ReportsMissingComponent()
    {
        using var world = World.CreateWorld();
        var entity = world.CreateEntity();

        entity.TryGetRef<Health>(out var exists);
        Assert.IsFalse(exists);

        entity.Set(new Health { Value = 1 });
        var copy = entity;
        entity.Dispose();
        copy.TryGetRef<Health>(out exists);
        Assert.IsFalse(exists, "disposed entity");

        default(Entity).TryGetRef<Health>(out exists);
        Assert.IsFalse(exists, "null entity");
    }

    [TestMethod]
    public void TryGetRef_SupportsTags()
    {
        using var world = World.CreateWorld();
        var entity = world.CreateEntity();
        entity.Tag<Tag>();

        entity.TryGetRef<Tag>(out var exists);

        Assert.IsTrue(exists);
    }
}
