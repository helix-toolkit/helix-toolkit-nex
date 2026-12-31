namespace HelixToolkit.Nex.Tests;

[TestClass]
public sealed class PoolTests
{
    private sealed class Marker { }

    private sealed class Item(Action? onDispose = null) : IDisposable
    {
        public void Dispose() => onDispose?.Invoke();
    }

    [TestMethod]
    public void Destroy_InvalidatesTheHandle()
    {
        using var pool = new Pool<Marker, Item>();
        var first = pool.Create(new Item());
        pool.Destroy(first);
        var second = pool.Create(new Item());

        Assert.AreEqual(first.Index, second.Index, "The slot was not reused.");
        Assert.IsNull(pool.Get(first));
        Assert.IsNotNull(pool.Get(second));
        Assert.ThrowsExactly<ArgumentException>(() => pool.Destroy(first));
        Assert.AreEqual(1, pool.Count);
    }

    [TestMethod]
    [Timeout(60000)]
    public void CreateGetAndDestroy_OnSeveralThreads_KeepObjectsApart()
    {
        const int Threads = 8;
        const int Rounds = 200;
        const int Batch = 200; // Together more than the initial capacity
        using var pool = new Pool<Marker, Item>();
        using var start = new Barrier(Threads);
        var tasks = Enumerable
            .Range(0, Threads)
            .Select(_ =>
                Task.Factory.StartNew(
                    () =>
                    {
                        var items = new Item[Batch];
                        var handles = new Handle<Marker>[Batch];
                        start.SignalAndWait();
                        for (var round = 0; round < Rounds; ++round)
                        {
                            for (var i = 0; i < Batch; ++i)
                            {
                                items[i] = new Item();
                                handles[i] = pool.Create(items[i]);
                            }
                            for (var i = 0; i < Batch; ++i)
                            {
                                Assert.AreSame(items[i], pool.Get(handles[i]));
                                pool.Destroy(handles[i]);
                                Assert.IsNull(pool.Get(handles[i]));
                            }
                        }
                    },
                    TaskCreationOptions.LongRunning
                )
            )
            .ToArray();

        Task.WaitAll(tasks);
        Assert.AreEqual(0, pool.Count);
        Assert.AreEqual(-1, pool.LastObjectIndex);
    }

    [TestMethod]
    public void GetSnapshot_KeepsTheSlots()
    {
        using var pool = new Pool<Marker, Item>();
        Item[] items = [new(), new(), new()];
        var handles = items.Select(item => pool.Create(item)).ToArray();
        pool.Destroy(handles[1]);

        CollectionAssert.AreEqual(new[] { items[0], null, items[2] }, pool.GetSnapshot());
        CollectionAssert.AreEqual(new[] { items[0], null }, pool.GetSnapshot(2));
    }

    [TestMethod]
    [Timeout(60000)]
    public void Destroy_OfOneHandleOnTwoThreads_DisposesOnce()
    {
        using var pool = new Pool<Marker, Item>();
        var handle = default(Handle<Marker>);
        var disposed = 0;
        var other = Task.CompletedTask;
        handle = pool.Create(
            new Item(() =>
            {
                if (++disposed == 1)
                {
                    other = Task.Run(() => pool.Destroy(handle));
                    ((IAsyncResult)other).AsyncWaitHandle.WaitOne();
                }
            })
        );

        pool.Destroy(handle);

        Assert.AreEqual(1, disposed);
        Assert.IsInstanceOfType<ArgumentException>(other.Exception?.InnerException);
        Assert.AreEqual(0, pool.Count);
    }

    /// <summary>
    /// Disposing GPU resources takes the locks of the submits, whose owners may create resources.
    /// </summary>
    [TestMethod]
    [Timeout(60000)]
    public void Destroy_DoesNotBlockOtherThreadsWhileDisposing()
    {
        using var pool = new Pool<Marker, Item>();
        var created = false;
        var handle = pool.Create(
            new Item(() =>
                created = Task.Run(() => pool.Create(new Item())).Wait(TimeSpan.FromSeconds(10))
            )
        );

        pool.Destroy(handle);

        Assert.IsTrue(created, "The pool was locked during Dispose.");
        Assert.AreEqual(1, pool.Count);
    }
}
