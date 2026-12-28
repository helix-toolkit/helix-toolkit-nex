namespace HelixToolkit.Nex.ECS.Tests;

/// <summary>
/// Worlds and component managers are looked up without a lock while other threads create and dispose worlds.
/// </summary>
[TestClass]
public class WorldLookupConcurrencyTest
{
    private struct Tag { }

    private struct Value
    {
        public int Number;
    }

    [TestMethod]
    public void Lookup_WhileWorldsAreCreatedAndDisposed_NeverFindsWrongWorld()
    {
        using var stable = World.CreateWorld();
        var stableEntity = stable.CreateEntity();
        stableEntity.Set(new Value { Number = 42 });

        // An entity of a disposed world must stay invalid, also when its world id is reused
        var old = World.CreateWorld();
        var staleEntity = old.CreateEntity();
        old.Dispose();

        const int rounds = 100; // Below 255, where the world generation wraps
        using var stop = new CancellationTokenSource();
        var readers = new Task<long>[3];
        for (var i = 0; i < readers.Length; ++i)
        {
            readers[i] = Task.Factory.StartNew(
                () =>
                {
                    long reads = 0;
                    do
                    {
                        Assert.AreSame(stable, stableEntity.World);
                        Assert.AreEqual(42, stableEntity.Get<Value>().Number);
                        Assert.IsNull(staleEntity.World);
                        reads++;
                    } while (!stop.IsCancellationRequested);
                    return reads;
                },
                TaskCreationOptions.LongRunning
            );
        }

        try
        {
            // Two threads, so that ids and managers are also created concurrently
            Parallel.For(
                0,
                rounds,
                new ParallelOptions { MaxDegreeOfParallelism = 2 },
                i =>
                {
                    using var world = World.CreateWorld();
                    var entity = world.CreateEntity();
                    entity.Set(new Value { Number = i });
                    Assert.AreSame(world, entity.World);
                    Assert.AreEqual(i, entity.Get<Value>().Number);
                }
            );
        }
        finally
        {
            stop.Cancel();
        }

        Task.WaitAll(readers); // Rethrows failed assertions
        Assert.IsTrue(readers.All(r => r.Result > 0));
    }

    [TestMethod]
    public void GetOrCreateManager_OnSeveralThreads_CreatesOneManager()
    {
        AssertCreatesOneManager(world => world.GetComponents<Value>());
        AssertCreatesOneManager(world => TagManager<Tag>.GetOrCreateManager(world.Id));
    }

    private static void AssertCreatesOneManager(Func<World, object?> getManager)
    {
        for (var round = 0; round < 50; ++round)
        {
            using var world = World.CreateWorld();
            var managers = new object?[4];
            using var barrier = new Barrier(managers.Length);
            var threads = Enumerable
                .Range(0, managers.Length)
                .Select(i => new Thread(() =>
                {
                    barrier.SignalAndWait();
                    managers[i] = getManager(world);
                }))
                .ToArray();
            Array.ForEach(threads, t => t.Start());
            Array.ForEach(threads, t => t.Join());

            Assert.IsNotNull(managers[0]);
            foreach (var manager in managers)
            {
                Assert.AreSame(managers[0], manager);
            }
        }
    }
}
