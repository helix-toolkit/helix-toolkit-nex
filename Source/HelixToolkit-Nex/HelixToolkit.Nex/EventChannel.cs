using System.Collections.Concurrent;

namespace HelixToolkit.Nex;

/// <summary>
/// Selects the thread that runs the handler of a subscription.
/// </summary>
public enum EventDelivery
{
    /// <summary>
    /// The handler runs on the thread that calls <see cref="EventChannel.Publish"/> or
    /// <see cref="EventChannel.ProcessEvents"/>, whichever thread that is.
    /// </summary>
    AnyThread,

    /// <summary>
    /// The handler runs only on the thread that subscribed, so it needs no synchronization. On that
    /// thread it is called directly. An event from another thread is handed over: a thread with a
    /// <see cref="SynchronizationContext"/>, such as a UI thread, handles it automatically, any other
    /// thread during its next call of <see cref="EventChannel.ProcessEvents"/>.
    /// </summary>
    SubscriberThread,
}

/// <summary>
/// An isolated stream of events with its own subscribers and its own queue. An event never leaves the
/// channel it was published to. Every engine has a channel, so engines in one process do not see each
/// other's events. Create a channel with <see cref="EventBus.CreateChannel"/>.
/// </summary>
/// <remarks>
/// <para>
/// All members can be called from any thread. <see cref="Publish"/> takes no lock, and neither
/// <see cref="Publish"/> nor <see cref="PublishAsync"/> allocates per event once the queue has grown to
/// the number of events published between two calls of <see cref="ProcessEvents"/>.
/// </para>
/// <para>
/// Exceptions thrown by a handler are logged and do not reach the publisher or the other handlers.
/// </para>
/// </remarks>
public sealed class EventChannel : IDisposable
{
    private static readonly ILogger _logger = LogManager.Create<EventChannel>();

    private readonly ConcurrentDictionary<Type, Topic> _topics = new();

    // Guards the queue and the topics' queued events. Never held while a handler runs.
    private readonly object _queueLock = new();

    // One entry per queued event, naming the topic that holds it. This keeps the order across types.
    private List<Topic> _queue = [];
    private readonly List<Topic> _topicsWithEvents = [];

    // Held by the dispatching thread. Always taken before _queueLock.
    private readonly object _dispatchLock = new();
    private List<Topic> _dispatching = [];
    private bool _isDispatching;
    private volatile bool _disposed;

    // The subscriptions with EventDelivery.SubscriberThread. Replaced as a whole under _boundLock.
    private volatile IBoundSubscription[] _bound = [];
    private readonly object _boundLock = new();

    internal EventChannel(string name)
    {
        Name = name;
    }

    /// <summary>
    /// Gets the name of the channel, for diagnostics only.
    /// </summary>
    public string Name { get; }

    /// <summary>
    /// Subscribes to events of type <typeparamref name="TEvent"/>.
    /// </summary>
    /// <param name="handler">The handler to invoke for every event.</param>
    /// <param name="delivery">
    /// The thread that runs the handler. A thread that subscribes with
    /// <see cref="EventDelivery.SubscriberThread"/> and has no <see cref="SynchronizationContext"/> must
    /// call <see cref="ProcessEvents"/> regularly, since the events wait for it.
    /// </param>
    /// <returns>A subscription handle that can be disposed to unsubscribe.</returns>
    /// <exception cref="ObjectDisposedException">The channel was disposed.</exception>
    public IEventSubscription Subscribe<TEvent>(
        Action<TEvent> handler,
        EventDelivery delivery = EventDelivery.AnyThread
    )
        where TEvent : IEvent
    {
        ArgumentNullException.ThrowIfNull(handler);
        ObjectDisposedException.ThrowIf(_disposed, this);
        var topic = (Topic<TEvent>)_topics.GetOrAdd(
            typeof(TEvent),
            static (_, name) => new Topic<TEvent>(name),
            Name
        );
        if (delivery == EventDelivery.AnyThread)
        {
            return topic.Add(new Subscription<TEvent>(topic, handler));
        }
        var bound = new BoundSubscription<TEvent>(this, topic, handler);
        lock (_boundLock)
        {
            _bound = [.. _bound, bound];
        }
        return topic.Add(bound);
    }

    /// <summary>
    /// Invokes the handlers on the calling thread before returning. Handlers bound to another thread
    /// (<see cref="EventDelivery.SubscriberThread"/>) run later on theirs.
    /// </summary>
    /// <exception cref="ObjectDisposedException">The channel was disposed.</exception>
    public void Publish<TEvent>(TEvent eventData)
        where TEvent : IEvent
    {
        // Debug builds would box a struct to compare it with null
        if (!typeof(TEvent).IsValueType && eventData is null)
        {
            throw new ArgumentNullException(nameof(eventData));
        }
        ObjectDisposedException.ThrowIf(_disposed, this);
        FindTopic<TEvent>()?.Dispatch(eventData);
    }

    /// <summary>
    /// Queues an event until the next call of <see cref="ProcessEvents"/>. Events are dispatched in the
    /// order they were published.
    /// </summary>
    /// <remarks>
    /// The event is dropped when nobody subscribes to its type, so that a channel nobody processes does
    /// not grow, and when the channel was disposed, since resources may outlive their engine.
    /// </remarks>
    public void PublishAsync<TEvent>(TEvent eventData)
        where TEvent : IEvent
    {
        // Debug builds would box a struct to compare it with null
        if (!typeof(TEvent).IsValueType && eventData is null)
        {
            throw new ArgumentNullException(nameof(eventData));
        }
        var topic = FindTopic<TEvent>();
        if (topic is null || topic.Count == 0)
        {
            return;
        }
        lock (_queueLock)
        {
            if (_disposed)
            {
                return;
            }
            if (topic.Enqueue(eventData))
            {
                _topicsWithEvents.Add(topic);
            }
            _queue.Add(topic);
        }
    }

    /// <summary>
    /// Dispatches the queued events on the calling thread, including those published by the handlers, and
    /// runs the handlers bound to this thread for the events other threads handed over.
    /// </summary>
    /// <remarks>
    /// Only one thread dispatches at a time; others wait for it. Every event queued before the call has
    /// therefore been handled when the call returns. A call from within a handler returns immediately,
    /// because the outer call dispatches the remaining events.
    /// </remarks>
    /// <exception cref="ObjectDisposedException">The channel was disposed.</exception>
    public void ProcessEvents()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        do
        {
            if (!DispatchQueue())
            {
                return;
            }
        } while (RunBoundHandlers());
    }

    /// <returns><see langword="false"/> when called by a handler, which must not dispatch.</returns>
    private bool DispatchQueue()
    {
        lock (_dispatchLock)
        {
            if (_isDispatching)
            {
                return false;
            }
            _isDispatching = true;
            try
            {
                while (TakeQueuedEvents())
                {
                    foreach (var topic in _dispatching)
                    {
                        topic.DispatchNext();
                    }
                }
            }
            finally
            {
                _isDispatching = false;
            }
        }
        return true;
    }

    /// <summary>
    /// Runs the handlers bound to the current thread. No lock is held, only this thread runs them.
    /// </summary>
    /// <returns>Whether there were any events.</returns>
    private bool RunBoundHandlers()
    {
        var any = false;
        foreach (var subscription in _bound)
        {
            any |= subscription.RunOnOwner();
        }
        return any;
    }

    private void RemoveBound(IBoundSubscription subscription)
    {
        lock (_boundLock)
        {
            _bound = Array.FindAll(_bound, s => !ReferenceEquals(s, subscription));
        }
    }

    /// <summary>
    /// Gets the number of subscribers for a specific event type.
    /// </summary>
    public int GetSubscriberCount<TEvent>()
        where TEvent : IEvent
    {
        return FindTopic<TEvent>()?.Count ?? 0;
    }

    /// <summary>
    /// Removes all subscribers and drops the queued events.
    /// </summary>
    public void Dispose()
    {
        lock (_queueLock)
        {
            _disposed = true;
            _queue.Clear();
            foreach (var topic in _topicsWithEvents)
            {
                topic.ClearQueue();
            }
            _topicsWithEvents.Clear();
        }
        foreach (var topic in _topics.Values)
        {
            topic.RemoveAll();
        }
        foreach (var subscription in _bound)
        {
            subscription.Dispose();
        }
    }

    private bool TakeQueuedEvents()
    {
        _dispatching.Clear();
        lock (_queueLock)
        {
            (_queue, _dispatching) = (_dispatching, _queue);
            foreach (var topic in _topicsWithEvents)
            {
                topic.TakeQueue();
            }
            _topicsWithEvents.Clear();
        }
        return _dispatching.Count > 0;
    }

    private Topic<TEvent>? FindTopic<TEvent>()
        where TEvent : IEvent
    {
        return _topics.TryGetValue(typeof(TEvent), out var topic) ? (Topic<TEvent>)topic : null;
    }

    /// <summary>
    /// The subscribers and queued events of one event type.
    /// </summary>
    private abstract class Topic
    {
        public abstract void DispatchNext();
        public abstract void TakeQueue();
        public abstract void ClearQueue();
        public abstract void RemoveAll();
    }

    private sealed class Topic<TEvent>(string channelName) : Topic
        where TEvent : IEvent
    {
        // Replaced as a whole under _subscribersLock, so a dispatch reads it without a lock and is not
        // affected by handlers that subscribe or unsubscribe.
        private volatile Subscription<TEvent>[] _subscribers = [];
        private readonly object _subscribersLock = new();

        private List<TEvent> _queue = [];
        private List<TEvent> _dispatching = [];
        private int _next;

        public int Count => _subscribers.Length;

        public IEventSubscription Add(Subscription<TEvent> subscription)
        {
            lock (_subscribersLock)
            {
                _subscribers = [.. _subscribers, subscription];
            }
            return subscription;
        }

        public void Remove(Subscription<TEvent> subscription)
        {
            lock (_subscribersLock)
            {
                _subscribers = Array.FindAll(_subscribers, s => !ReferenceEquals(s, subscription));
            }
        }

        public override void RemoveAll()
        {
            lock (_subscribersLock)
            {
                _subscribers = [];
            }
        }

        public void Dispatch(TEvent eventData)
        {
            foreach (var subscription in _subscribers)
            {
                try
                {
                    subscription.Deliver(eventData);
                }
                catch (Exception ex)
                {
                    LogFailure(ex, channelName);
                }
            }
        }

        public static void LogFailure(Exception ex, string channelName) =>
            _logger.LogError(
                ex,
                "A handler of {EVENT} on channel '{CHANNEL}' failed.",
                typeof(TEvent).Name,
                channelName
            );

        /// <returns>Whether this is the first queued event.</returns>
        public bool Enqueue(TEvent eventData)
        {
            _queue.Add(eventData);
            return _queue.Count == 1;
        }

        public override void ClearQueue()
        {
            _queue.Clear();
        }

        public override void TakeQueue()
        {
            (_queue, _dispatching) = (_dispatching, _queue);
        }

        public override void DispatchNext()
        {
            Dispatch(_dispatching[_next]);
            if (++_next == _dispatching.Count)
            {
                // The events may reference large resources
                _dispatching.Clear();
                _next = 0;
            }
        }
    }

    private class Subscription<TEvent>(Topic<TEvent> topic, Action<TEvent> handler) : IEventSubscription
        where TEvent : IEvent
    {
        protected readonly Action<TEvent> _handler = handler;

        public virtual void Deliver(TEvent eventData) => _handler(eventData);

        public virtual void Dispose() => topic.Remove(this);
    }

    private interface IBoundSubscription : IDisposable
    {
        /// <summary>Runs the handler for the waiting events if this is the subscriber's thread.</summary>
        bool RunOnOwner();
    }

    /// <summary>
    /// A subscription whose handler runs only on the thread that created it.
    /// </summary>
    private sealed class BoundSubscription<TEvent>(
        EventChannel channel,
        Topic<TEvent> topic,
        Action<TEvent> handler
    ) : Subscription<TEvent>(topic, handler), IBoundSubscription
        where TEvent : IEvent
    {
        private readonly Thread _owner = Thread.CurrentThread;
        private readonly SynchronizationContext? _context = SynchronizationContext.Current;

        // Guards _waiting. Never held while the handler runs.
        private readonly object _lock = new();
        private List<TEvent> _waiting = [];
        private volatile bool _disposed;

        // Used by the owner only
        private List<TEvent> _running = [];
        private bool _isRunning;
        private bool _missedCall;

        public override void Deliver(TEvent eventData)
        {
            if (ReferenceEquals(Thread.CurrentThread, _owner))
            {
                RunOnOwner(); // Events of other threads that were published earlier
                if (!_disposed)
                {
                    _handler(eventData);
                }
                return;
            }
            if (!_owner.IsAlive)
            {
                Dispose(); // Nobody will ever handle the events
                return;
            }
            bool first;
            lock (_lock)
            {
                if (_disposed)
                {
                    return;
                }
                _waiting.Add(eventData);
                first = _waiting.Count == 1;
            }
            if (first)
            {
                Post();
            }
        }

        // Has no effect if the context does not return to the thread; ProcessEvents does it then
        private void Post() =>
            _context?.Post(static s => ((IBoundSubscription)s!).RunOnOwner(), this);

        public bool RunOnOwner()
        {
            if (!ReferenceEquals(Thread.CurrentThread, _owner))
            {
                return false;
            }
            if (_isRunning)
            {
                // A handler pumps messages, for example in a modal dialog, and this may be the only
                // callback for the waiting events.
                _missedCall = true;
                return false;
            }
            lock (_lock)
            {
                if (_waiting.Count == 0)
                {
                    return false;
                }
                (_waiting, _running) = (_running, _waiting);
            }
            _isRunning = true;
            foreach (var eventData in _running)
            {
                if (_disposed)
                {
                    break;
                }
                try
                {
                    _handler(eventData);
                }
                catch (Exception ex)
                {
                    Topic<TEvent>.LogFailure(ex, channel.Name);
                }
            }
            _running.Clear();
            _isRunning = false;
            if (_missedCall)
            {
                _missedCall = false;
                Post();
            }
            return true;
        }

        public override void Dispose()
        {
            lock (_lock)
            {
                _disposed = true;
                _waiting.Clear();
            }
            base.Dispose();
            channel.RemoveBound(this);
        }
    }
}
