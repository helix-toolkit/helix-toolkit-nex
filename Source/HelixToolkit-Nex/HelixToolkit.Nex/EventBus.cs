namespace HelixToolkit.Nex;

/// <summary>
/// Base interface for all events that can be published through an <see cref="EventChannel"/>
/// </summary>
public interface IEvent { }

/// <summary>
/// Event subscription handle that can be disposed to unsubscribe
/// </summary>
public interface IEventSubscription : IDisposable { }

/// <summary>
/// Creates event channels and offers a channel of its own, which <see cref="Instance"/> makes available
/// to the whole process.
/// </summary>
/// <remarks>
/// Events about the resources of an engine are published to the channel of that engine, not to
/// <see cref="Instance"/>. Use <see cref="Instance"/> only for events that concern the whole process:
/// every engine dispatches them, so the handlers run on the render thread of any of the engines.
/// </remarks>
public sealed class EventBus : IDisposable
{
    private readonly EventChannel _channel = CreateChannel(nameof(EventBus));

    /// <summary>
    /// Gets the bus shared by the whole process.
    /// </summary>
    public static EventBus Instance { get; } = new();

    /// <summary>
    /// Creates a channel that is independent of the bus and of all other channels. The caller owns it.
    /// </summary>
    /// <param name="name">A name for diagnostics. It does not need to be unique.</param>
    public static EventChannel CreateChannel(string name) => new(name);

    /// <inheritdoc cref="EventChannel.Subscribe"/>
    public IEventSubscription Subscribe<TEvent>(
        Action<TEvent> handler,
        EventDelivery delivery = EventDelivery.AnyThread
    )
        where TEvent : IEvent => _channel.Subscribe(handler, delivery);

    /// <inheritdoc cref="EventChannel.Publish"/>
    public void Publish<TEvent>(TEvent eventData)
        where TEvent : IEvent => _channel.Publish(eventData);

    /// <inheritdoc cref="EventChannel.PublishAsync"/>
    public void PublishAsync<TEvent>(TEvent eventData)
        where TEvent : IEvent => _channel.PublishAsync(eventData);

    /// <inheritdoc cref="EventChannel.ProcessEvents"/>
    public void ProcessEvents() => _channel.ProcessEvents();

    /// <inheritdoc cref="EventChannel.GetSubscriberCount"/>
    public int GetSubscriberCount<TEvent>()
        where TEvent : IEvent => _channel.GetSubscriberCount<TEvent>();

    /// <inheritdoc/>
    public void Dispose() => _channel.Dispose();
}
