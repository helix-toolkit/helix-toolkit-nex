namespace HelixToolkit.Nex.ECS.Events;

internal static class ECSEventBus
{
    // One entry per message type in use. Replaced as a whole under _cleanersLock.
    private static volatile Action<int>[] _cleaners = [];
    private static readonly object _cleanersLock = new();

    private static class Subscriptions<T>
    {
        public static readonly SubscriptionHandler<T>[] Containers = new SubscriptionHandler<T>[
            Limits.MaxWorldId + 1
        ];

        static Subscriptions()
        {
            var containers = Containers;
            for (var i = 0; i < containers.Length; ++i)
            {
                containers[i] = new SubscriptionHandler<T>();
            }
            lock (_cleanersLock)
            {
                _cleaners = [.. _cleaners, worldId => containers[worldId].Clear()];
            }
        }
    }

    /// <summary>
    /// Sends a message to the handlers of a world. Does nothing when the world was disposed.
    /// </summary>
    public static void Send<TMessage>(World world, TMessage message)
    {
        var worldId = world.Id;
        if (worldId == 0)
        {
            return;
        }
        Subscriptions<TMessage>.Containers[worldId].Publish(world, message);
    }

    /// <summary>
    /// Removes the subscriptions of all message types for a world. Must be called before the id is
    /// released, otherwise it could remove those of the next world with the same id.
    /// </summary>
    public static void ClearWorld(int worldId)
    {
        foreach (var clean in _cleaners)
        {
            clean(worldId);
        }
    }

    /// <summary>
    /// Registers a handler for the messages of a world. The handler of a disposed world is never called.
    /// </summary>
    public static Subscription Register<TMessage>(World world, Action<World, TMessage> action)
    {
        var worldId = world.Id;
        // Nothing would ever clear the container of id 0, so it would keep the handler alive
        var container =
            worldId == 0
                ? new SubscriptionHandler<TMessage>()
                : Subscriptions<TMessage>.Containers[worldId];
        return container.Subscribe(action);
    }

    /// <summary>
    /// A high-performance, array-based subscription handler with sender context that avoids heap allocations
    /// during publish operations. Supports struct-based subscription handles for easy unsubscription.
    /// </summary>
    /// <typeparam name="TMessage">The type of message to handle.</typeparam>
    public sealed class SubscriptionHandler<TMessage>
    {
        private Action<World, TMessage>?[] _handlers = [];
        private int _count;

        // Incremented by Clear, so that older subscriptions cannot remove a newer handler in their slot
        private int _version;
        private readonly object _lock = new();

        /// <summary>
        /// Gets the number of active subscriptions.
        /// </summary>
        public int Count => _count;

        /// <summary>
        /// Subscribes an action to receive messages.
        /// </summary>
        /// <param name="action">The action to invoke when a message is received.</param>
        /// <returns>A subscription handle that can be disposed to unsubscribe.</returns>
        public Subscription Subscribe(Action<World, TMessage> action)
        {
            ArgumentNullException.ThrowIfNull(action);

            lock (_lock)
            {
                // Find an empty slot or expand
                for (var i = 0; i < _handlers.Length; i++)
                {
                    if (_handlers[i] is null)
                    {
                        _handlers[i] = action;
                        _count++;
                        return new Subscription.SubscriptionT<TMessage>(this, i, _version);
                    }
                }

                // No empty slot, expand array
                var newIndex = _handlers.Length;
                var newSize = Math.Max(4, _handlers.Length * 2);
                Array.Resize(ref _handlers, newSize);
                _handlers[newIndex] = action;
                _count++;
                return new Subscription.SubscriptionT<TMessage>(this, newIndex, _version);
            }
        }

        /// <summary>
        /// Publishes a message to all subscribed handlers.
        /// </summary>
        /// <param name="sender">The sender of the message.</param>
        /// <param name="message">The message to publish.</param>
        public void Publish(World sender, TMessage message)
        {
            // Take a local reference to avoid issues if array is resized during iteration
            var handlers = _handlers;
            for (var i = 0; i < handlers.Length; i++)
            {
                handlers[i]?.Invoke(sender, message);
                if (sender.Id == 0)
                {
                    return; // The handler disposed the world
                }
            }
        }

        /// <summary>
        /// Removes all subscriptions.
        /// </summary>
        public void Clear()
        {
            lock (_lock)
            {
                // Not cleared in place: a running Publish must not see the handlers of the next world
                _handlers = [];
                _count = 0;
                _version++;
            }
        }

        internal void Unsubscribe(int index, int version)
        {
            lock (_lock)
            {
                if (
                    version == _version
                    && index >= 0
                    && index < _handlers.Length
                    && _handlers[index] is not null
                )
                {
                    _handlers[index] = null;
                    _count--;
                }
            }
        }
    }
}

/// <summary>
/// A struct-based subscription handle that can be disposed to unsubscribe.
/// </summary>
public abstract class Subscription : IDisposable
{
    private readonly int _index;
    private bool _disposed = false;

    internal Subscription(int index)
    {
        _index = index;
    }

    protected abstract void OnDispose();

    /// <summary>
    /// Unsubscribes from the subscription handler.
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        OnDispose();
        _disposed = true;
    }

    internal sealed class SubscriptionT<TMessage> : Subscription
    {
        private readonly ECSEventBus.SubscriptionHandler<TMessage> _handler;
        private readonly int _version;

        internal SubscriptionT(
            ECSEventBus.SubscriptionHandler<TMessage> handler,
            int index,
            int version
        )
            : base(index)
        {
            _handler = handler;
            _version = version;
        }

        protected override void OnDispose()
        {
            _handler.Unsubscribe(_index, _version);
        }
    }
}
