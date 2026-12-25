namespace HelixToolkit.Nex.Tests;

[TestClass]
public sealed class EventChannelTests
{
    private readonly record struct Number(int Publisher, int Value) : IEvent;

    private readonly record struct Text(string Value) : IEvent;

    [TestMethod]
    public void Events_StayInTheirChannel()
    {
        using var a = EventBus.CreateChannel("A");
        using var b = EventBus.CreateChannel("B");
        var received = new List<string>();
        a.Subscribe<Text>(e => received.Add("a" + e.Value));
        b.Subscribe<Text>(e => received.Add("b" + e.Value));
        using var shared = EventBus.Instance.Subscribe<Text>(e => received.Add("shared"));

        a.Publish(new Text("1"));
        a.PublishAsync(new Text("2"));
        b.ProcessEvents();
        EventBus.Instance.ProcessEvents();
        CollectionAssert.AreEqual(new[] { "a1" }, received, "Another channel dispatched the event.");
        a.ProcessEvents();

        CollectionAssert.AreEqual(new[] { "a1", "a2" }, received);
    }

    [TestMethod]
    public void QueuedEvents_KeepTheirOrderAcrossTypes()
    {
        using var channel = EventBus.CreateChannel("Test");
        var received = new List<string>();
        channel.Subscribe<Text>(e => received.Add(e.Value));
        channel.Subscribe<Number>(e => received.Add(e.Value.ToString()));

        for (var round = 0; round < 3; ++round)
        {
            received.Clear();
            channel.PublishAsync(new Text("a"));
            channel.PublishAsync(new Number(0, 1));
            channel.PublishAsync(new Number(0, 2));
            channel.PublishAsync(new Text("b"));
            channel.ProcessEvents();
            CollectionAssert.AreEqual(new[] { "a", "1", "2", "b" }, received);
        }
    }

    [TestMethod]
    public void EventsPublishedByHandlers_AreDispatchedByTheSameCall()
    {
        using var channel = EventBus.CreateChannel("Test");
        var received = new List<int>();
        channel.Subscribe<Number>(e =>
        {
            if (e.Value < 3)
            {
                channel.PublishAsync(e with { Value = e.Value + 1 });
                channel.ProcessEvents(); // Leaves the event to the outer call
            }
            received.Add(e.Value);
        });

        channel.PublishAsync(new Number(0, 1));
        channel.ProcessEvents();

        CollectionAssert.AreEqual(new[] { 1, 2, 3 }, received);
    }

    [TestMethod]
    public void AFailingHandler_DoesNotLoseQueuedEvents()
    {
        using var channel = EventBus.CreateChannel("Test");
        var received = new List<int>();
        channel.Subscribe<Number>(_ => throw new InvalidOperationException());
        channel.Subscribe<Number>(e => received.Add(e.Value));

        channel.PublishAsync(new Number(0, 1));
        channel.PublishAsync(new Number(0, 2));
        channel.ProcessEvents();

        CollectionAssert.AreEqual(new[] { 1, 2 }, received);
    }

    [TestMethod]
    public void EventsWithoutSubscribers_AreNotQueued()
    {
        using var channel = EventBus.CreateChannel("Test");
        channel.PublishAsync(new Number(0, 1));
        channel.Subscribe<Number>(_ => Assert.Fail("The event was queued."));
        channel.ProcessEvents();
    }

    [TestMethod]
    public void DisposedChannel_IgnoresQueuedEventsOfResourcesThatOutliveIt()
    {
        var channel = EventBus.CreateChannel("Test");
        var subscription = channel.Subscribe<Number>(_ => Assert.Fail("The channel is disposed."));
        channel.PublishAsync(new Number(0, 1));
        channel.Dispose();
        channel.Dispose();

        channel.PublishAsync(new Number(0, 2));
        subscription.Dispose();

        Assert.AreEqual(0, channel.GetSubscriberCount<Number>());
        Assert.ThrowsException<ObjectDisposedException>(() => channel.Publish(new Number(0, 1)));
        Assert.ThrowsException<ObjectDisposedException>(channel.ProcessEvents);
    }

    [TestMethod]
    public void ConcurrentPublishersAndDispatchers_DeliverEachEventOnceAndInOrder()
    {
        const int publishers = 4;
        const int count = 50_000;
        using var channel = EventBus.CreateChannel("Test");
        var next = new int[publishers];
        var errors = 0;
        var inside = 0;
        // Not synchronized: only one thread dispatches at a time
        channel.Subscribe<Number>(e =>
        {
            if (Interlocked.Increment(ref inside) != 1 || next[e.Publisher]++ != e.Value)
            {
                ++errors;
            }
            Interlocked.Decrement(ref inside);
        });
        using var stop = new CancellationTokenSource();
        var dispatchers = Enumerable
            .Range(0, 2)
            .Select(_ =>
                Task.Factory.StartNew(
                    () =>
                    {
                        while (!stop.IsCancellationRequested)
                        {
                            channel.ProcessEvents();
                            // Subscribers may come and go meanwhile
                            channel.Subscribe<Number>(_ => { }).Dispose();
                        }
                    },
                    TaskCreationOptions.LongRunning
                )
            )
            .ToArray();

        Parallel.For(
            0,
            publishers,
            new ParallelOptions { MaxDegreeOfParallelism = publishers },
            p =>
            {
                for (var i = 0; i < count; ++i)
                {
                    channel.PublishAsync(new Number(p, i));
                }
            }
        );
        stop.Cancel();
        Task.WaitAll(dispatchers);
        channel.ProcessEvents();

        Assert.AreEqual(0, errors);
        CollectionAssert.AreEqual(Enumerable.Repeat(count, publishers).ToArray(), next);
        Assert.AreEqual(1, channel.GetSubscriberCount<Number>());
    }

    [TestMethod]
    public void ProcessEvents_WaitsForEventsAnotherThreadIsDispatching()
    {
        using var channel = EventBus.CreateChannel("Test");
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var handled = false;
        channel.Subscribe<Number>(_ =>
        {
            entered.Set();
            release.Wait(TimeSpan.FromSeconds(10));
            Volatile.Write(ref handled, true);
        });
        channel.PublishAsync(new Number(0, 1));
        var other = Task.Run(channel.ProcessEvents);
        Assert.IsTrue(entered.Wait(TimeSpan.FromSeconds(10)));

        var seen = Task.Run(() =>
        {
            channel.ProcessEvents();
            return Volatile.Read(ref handled);
        });
        Assert.IsFalse(seen.Wait(50), "The event is still being handled.");
        release.Set();

        Assert.IsTrue(seen.Wait(TimeSpan.FromSeconds(10)) && seen.Result);
        other.Wait();
    }

    [TestMethod]
    public void BoundHandler_RunsDirectlyOnItsThread_AndLaterForOtherThreads()
    {
        RunOnThread(() =>
        {
            using var channel = EventBus.CreateChannel("Test");
            var received = new List<int>();
            var threads = new HashSet<Thread>();
            channel.Subscribe<Number>(
                e =>
                {
                    received.Add(e.Value);
                    threads.Add(Thread.CurrentThread);
                },
                EventDelivery.SubscriberThread
            );

            channel.Publish(new Number(0, 1));
            CollectionAssert.AreEqual(new[] { 1 }, received, "Same thread: no detour.");

            RunOnThread(() => channel.Publish(new Number(0, 2)));
            RunOnThread(() =>
            {
                channel.PublishAsync(new Number(0, 3));
                channel.ProcessEvents(); // Another thread dispatches the queue
            });
            CollectionAssert.AreEqual(new[] { 1 }, received, "The handler ran on another thread.");

            channel.Publish(new Number(0, 4)); // Must not overtake the waiting events
            CollectionAssert.AreEqual(new[] { 1, 2, 3, 4 }, received);

            RunOnThread(() => channel.Publish(new Number(0, 5)));
            channel.ProcessEvents();
            CollectionAssert.AreEqual(new[] { 1, 2, 3, 4, 5 }, received);
            CollectionAssert.AreEqual(new[] { Thread.CurrentThread }, threads.ToArray());
        });
    }

    [TestMethod]
    public void BoundHandler_OnAThreadWithASynchronizationContext_NeedsNoProcessEvents()
    {
        RunOnThread(() =>
        {
            var context = new PumpContext();
            SynchronizationContext.SetSynchronizationContext(context);
            using var channel = EventBus.CreateChannel("Test");
            var received = new List<int>();
            channel.Subscribe<Number>(e => received.Add(e.Value), EventDelivery.SubscriberThread);

            RunOnThread(() =>
            {
                channel.Publish(new Number(0, 1));
                channel.Publish(new Number(0, 2));
            });
            Assert.AreEqual(0, received.Count);
            Assert.AreEqual(1, context.RunPosted(), "One callback handles all waiting events.");

            CollectionAssert.AreEqual(new[] { 1, 2 }, received);
        });
    }

    [TestMethod]
    public void BoundHandler_ThatPumpsMessages_StillReceivesLaterEvents()
    {
        RunOnThread(() =>
        {
            var context = new PumpContext();
            SynchronizationContext.SetSynchronizationContext(context);
            using var channel = EventBus.CreateChannel("Test");
            var received = new List<int>();
            channel.Subscribe<Number>(
                e =>
                {
                    received.Add(e.Value);
                    if (e.Value == 1)
                    {
                        // Like a modal dialog: the callback for event 2 runs inside this handler
                        RunOnThread(() => channel.Publish(new Number(0, 2)));
                        Assert.AreEqual(1, context.RunPosted());
                    }
                },
                EventDelivery.SubscriberThread
            );

            RunOnThread(() => channel.Publish(new Number(0, 1)));
            context.RunPosted();
            CollectionAssert.AreEqual(new[] { 1, 2 }, received);

            RunOnThread(() => channel.Publish(new Number(0, 3)));
            context.RunPosted();
            CollectionAssert.AreEqual(new[] { 1, 2, 3 }, received);
        });
    }

    [TestMethod]
    public void BoundHandler_IsNotCalledAfterUnsubscribing()
    {
        RunOnThread(() =>
        {
            using var channel = EventBus.CreateChannel("Test");
            var subscription = channel.Subscribe<Number>(
                _ => Assert.Fail("Unsubscribed."),
                EventDelivery.SubscriberThread
            );
            RunOnThread(() => channel.Publish(new Number(0, 1)));

            subscription.Dispose();
            channel.ProcessEvents();

            Assert.AreEqual(0, channel.GetSubscriberCount<Number>());
        });
    }

    [TestMethod]
    public void BoundSubscription_EndsWithItsThread()
    {
        using var channel = EventBus.CreateChannel("Test");
        RunOnThread(() => channel.Subscribe<Number>(_ => { }, EventDelivery.SubscriberThread));
        Assert.AreEqual(1, channel.GetSubscriberCount<Number>());

        channel.Publish(new Number(0, 1));

        Assert.AreEqual(0, channel.GetSubscriberCount<Number>());
    }

    [TestMethod]
    public void BoundHandler_ReceivesEverythingFromConcurrentPublishers()
    {
        const int publishers = 4;
        const int count = 20_000;
        RunOnThread(() =>
        {
            using var channel = EventBus.CreateChannel("Test");
            var next = new int[publishers];
            var errors = 0;
            var owner = Thread.CurrentThread;
            channel.Subscribe<Number>(
                e =>
                {
                    if (Thread.CurrentThread != owner || next[e.Publisher]++ != e.Value)
                    {
                        ++errors;
                    }
                },
                EventDelivery.SubscriberThread
            );
            var tasks = Enumerable
                .Range(0, publishers)
                .Select(p =>
                    Task.Factory.StartNew(
                        () =>
                        {
                            for (var i = 0; i < count; ++i)
                            {
                                channel.Publish(new Number(p, i));
                            }
                        },
                        TaskCreationOptions.LongRunning
                    )
                )
                .ToArray();
            while (!Array.TrueForAll(tasks, t => t.IsCompleted))
            {
                channel.ProcessEvents();
            }
            channel.ProcessEvents();

            Assert.AreEqual(0, errors);
            CollectionAssert.AreEqual(Enumerable.Repeat(count, publishers).ToArray(), next);
        });
    }

    /// <summary>Collects callbacks like the message loop of a UI thread.</summary>
    private sealed class PumpContext : SynchronizationContext
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<Action> _posted = new();

        public override void Post(SendOrPostCallback d, object? state) => _posted.Enqueue(() => d(state));

        public int RunPosted()
        {
            var count = 0;
            for (; _posted.TryDequeue(out var action); ++count)
            {
                action();
            }
            return count;
        }
    }

    /// <summary>Runs the action on a new thread and rethrows its exception.</summary>
    private static void RunOnThread(Action action)
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                error = ex;
            }
        })
        {
            IsBackground = true,
        };
        thread.Start();
        Assert.IsTrue(thread.Join(TimeSpan.FromSeconds(30)), "The thread hangs.");
        if (error is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
        }
    }

    [TestMethod]
    public void Publishing_DoesNotAllocateOnceTheQueueHasGrown()
    {
        using var channel = EventBus.CreateChannel("Test");
        var sum = 0L;
        channel.Subscribe<Number>(e => sum += e.Value);
        Run(); // Twice, because the queue consists of two buffers
        Run();

        var before = GC.GetAllocatedBytesForCurrentThread();
        Run();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.AreEqual(0L, allocated);
        Assert.AreEqual(6000L, sum);

        void Run()
        {
            for (var i = 0; i < 1000; ++i)
            {
                channel.Publish(new Number(0, 1));
                channel.PublishAsync(new Number(0, 1));
            }
            channel.ProcessEvents();
        }
    }
}
