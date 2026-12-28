using HelixToolkit.Nex.ECS.Events;

namespace HelixToolkit.Nex.ECS.Tests;

[TestClass]
public class EntityUpdateStateTest
{
    private struct Counter
    {
        public int Value;
    }

    [TestMethod]
    public void Update_ChangesStoredComponentAndNotifiesOnce()
    {
        using var world = World.CreateWorld();
        var entity = world.CreateEntity();
        entity.Set(new Counter { Value = 1 });
        var changes = 0;
        var seen = 0;
        using var sub = world.Register<ComponentChangedEvent<Counter>>(
            (_, msg) =>
            {
                Assert.AreEqual(ComponentOperations.Changed, msg.Operation);
                changes++;
                seen = msg.Entity.Get<Counter>().Value;
            }
        );

        entity.Update(5, static (ref Counter counter, int v) => counter.Value += v);

        Assert.AreEqual(6, entity.Get<Counter>().Value);
        Assert.AreEqual(1, changes);
        Assert.AreEqual(6, seen, "The event must be raised after the change.");
    }

    [TestMethod]
    public void Update_WithoutComponent_DoesNothing()
    {
        using var world = World.CreateWorld();
        var entity = world.CreateEntity();
        var changes = 0;
        using var sub = world.Register<ComponentChangedEvent<Counter>>((_, _) => changes++);

        entity.Update(5, static (ref Counter _, int _) => Assert.Fail("No component."));
        default(Entity).Update(5, static (ref Counter _, int _) => Assert.Fail("No entity."));

        Assert.IsFalse(entity.Has<Counter>());
        Assert.AreEqual(0, changes);
    }

    [TestMethod]
    public void Update_WithStaticLambda_DoesNotAllocate()
    {
        using var world = World.CreateWorld();
        var entity = world.CreateEntity();
        entity.Set(new Counter());
        AddTo(entity, 1); // Creates the cached delegate

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1000; ++i)
        {
            AddTo(entity, 1);
        }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.AreEqual(1001, entity.Get<Counter>().Value);
        // One allocation per call would be at least 24000 bytes; leaves room for the runtime itself
        Assert.IsLessThan(10_000L, allocated);

        static void AddTo(Entity entity, int value) =>
            entity.Update(value, static (ref Counter counter, int v) => counter.Value += v);
    }
}
