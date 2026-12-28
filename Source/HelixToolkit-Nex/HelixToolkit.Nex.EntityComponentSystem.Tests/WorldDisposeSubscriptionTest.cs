namespace HelixToolkit.Nex.ECS.Tests;

/// <summary>
/// A world id is reused after its world was disposed. Subscriptions must not survive into the next world.
/// </summary>
[TestClass]
public class WorldDisposeSubscriptionTest
{
    private readonly record struct Ping(int Value);

    private readonly record struct Pong(int Value);

    [TestMethod]
    public void Dispose_RemovesSubscriptions_EveryTimeAnIdIsReused()
    {
        var stalePings = 0;
        var stalePongs = 0;
        var world = World.CreateWorld();
        var id = world.Id;
        for (var i = 0; i < 3; ++i)
        {
            world.Register<Ping>((_, _) => stalePings++);
            world.Register<Pong>((_, _) => stalePongs++);
            world.Dispose();

            world = World.CreateWorld();
            Assert.AreEqual(id, world.Id, "The test needs the id to be reused.");
            world.Send(new Ping(i));
            world.Send(new Pong(i));
            Assert.AreEqual(0, stalePings, $"Round {i}");
            Assert.AreEqual(0, stalePongs, $"Round {i}");
        }
        world.Dispose();
    }

    [TestMethod]
    public void StaleSubscription_Dispose_KeepsHandlerOfNextWorld()
    {
        var old = World.CreateWorld();
        var id = old.Id;
        var stale = old.Register<Ping>((_, _) => { });
        old.Dispose();

        using var world = World.CreateWorld();
        Assert.AreEqual(id, world.Id, "The test needs the id to be reused.");
        var received = 0;
        using var sub = world.Register<Ping>((_, _) => received++);

        stale.Dispose();
        world.Send(new Ping(1));

        Assert.AreEqual(1, received);
    }

    [TestMethod]
    public void HandlerReplacesWorld_NextWorldDoesNotGetTheMessage()
    {
        var old = World.CreateWorld();
        var id = old.Id;
        World? next = null;
        var received = 0;
        old.Register<Ping>(
            (w, _) =>
            {
                w.Dispose();
                next = World.CreateWorld();
                next.Register<Ping>((_, _) => received++);
                next.Register<Ping>((_, _) => received++);
            }
        );
        old.Register<Ping>((_, _) => received++);

        old.Send(new Ping(1));

        Assert.IsNotNull(next);
        Assert.AreEqual(id, next.Id, "The test needs the id to be reused.");
        Assert.AreEqual(0, received);
        next.Send(new Ping(2));
        Assert.AreEqual(2, received);
        next.Dispose();
    }

    [TestMethod]
    public void DisposedWorld_Send_DoesNothing()
    {
        var world = World.CreateWorld();
        world.Dispose();
        var received = 0;
        using var sub = world.Register<Ping>((_, _) => received++);

        world.Send(new Ping(1));

        Assert.AreEqual(0, received);
    }
}
