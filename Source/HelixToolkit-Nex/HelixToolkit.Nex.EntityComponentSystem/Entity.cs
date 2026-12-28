using System.Diagnostics.CodeAnalysis;

namespace HelixToolkit.Nex.ECS;

/// <summary>
/// Mutates <paramref name="value"/> in place, without copying it in or out.
/// </summary>
/// <typeparam name="T">The component type.</typeparam>
/// <param name="value">The component, passed by reference.</param>
public delegate void RefAction<T>(ref T value);

/// <summary>
/// Mutates <paramref name="value"/> in place, using data from the caller.
/// </summary>
/// <typeparam name="T">The component type.</typeparam>
/// <typeparam name="TState">The type of the data.</typeparam>
/// <param name="value">The component, passed by reference.</param>
/// <param name="state">The data given by the caller.</param>
public delegate void RefAction<T, TState>(ref T value, TState state);

/// <summary>
/// Entity structure.
/// </summary>
/// <seealso cref="System.IDisposable" />
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct Entity : IDisposable, IEquatable<Entity>
{
    public static readonly Entity Null = new();

    static Entity()
    {
        Debug.Assert(NativeHelper.SizeOf<Entity>() == sizeof(int) * 2);
    }

    /// <summary>
    /// The entity version. Used to track entity generations.
    /// </summary>
    internal Generation Generation;
    public int Id { get; private set; }
    public readonly ushort Gen => Generation.EntityGeneration;
    public readonly byte WorldId => Generation.WorldId;
    private readonly ushort WorldGeneration => Generation.WorldGeneration;

    /// <summary>
    /// Gets the world.
    /// </summary>
    /// <value>
    /// The world.
    /// </value>
    public readonly World? World
    {
        get => World.GetWorld(Generation);
    }

    /// <summary>
    /// Gets or sets a value indicating whether this <see cref="Entity"/> is enabled.
    /// </summary>
    /// <value>
    ///   <c>true</c> if enabled; otherwise, <c>false</c>.
    /// </value>
    public bool Enabled
    {
        set
        {
            var world = World;
            if (world?.SetStateEnabled(Id, Generation, value) ?? false)
            {
                ECSEventBus.Send(world, new EntityEnableEvent(this, value));
            }
        }
        get { return World?.GetStateEnabled(Id, Generation) ?? false; }
    }

    /// <summary>
    /// Gets a value indicating whether this <see cref="Entity"/> is valid.
    /// </summary>
    /// <value>
    ///   <c>true</c> if valid; otherwise, <c>false</c>.
    /// </value>
    public bool Valid
    {
        get { return World?.HasEntity(Id, Generation) ?? false; }
    }

    internal Entity(World world, int id)
    {
        if (world != null)
        {
            Id = id;
            Generation = world.GetStateGeneration(world.Id, id);
        }
        else
        {
            Id = 0;
            Generation = new Generation();
        }
    }

    internal Entity(in Generation generation, int id)
    {
        Id = id;
        Generation = generation;
    }

    /// <summary>
    /// Set entity enable or disable.
    /// </summary>
    /// <param name="enabled"></param>
    public void SetEnabled(bool enabled)
    {
        Enabled = enabled;
    }

    #region Component Operation
    /// <summary>
    /// Sets the component.
    /// </summary>
    /// <typeparam name="T"></typeparam>
    /// <param name="component">The component.</param>
    /// <returns></returns>
    public readonly ResultCode Set<
        [DynamicallyAccessedMembers(
            DynamicallyAccessedMemberTypes.PublicFields
                | DynamicallyAccessedMemberTypes.NonPublicFields
        )]
    T
    >(ref T component)
    {
        if (component == null)
        {
            return ResultCode.InvalidState;
        }
        return World?.SetComponent<T>(this, ref component, out _) ?? ResultCode.InvalidState;
    }

    /// <summary>
    /// Sets the specified component.
    /// </summary>
    /// <typeparam name="T"></typeparam>
    /// <param name="component">The component.</param>
    /// <returns></returns>
    public readonly ResultCode Set<
        [DynamicallyAccessedMembers(
            DynamicallyAccessedMemberTypes.PublicFields
                | DynamicallyAccessedMemberTypes.NonPublicFields
        )]
    T
    >(T? component = default)
    {
        return component == null ? ResultCode.InvalidState : Set(ref component);
    }

    /// <summary>
    /// Adds a tag component (an empty struct with no instance fields) to this entity.
    /// Tag components carry no data and are used purely as markers/flags.
    /// No underlying data storage is allocated for tag components.
    /// </summary>
    /// <typeparam name="T">The tag component type (must be an empty struct).</typeparam>
    /// <returns></returns>
    public readonly ResultCode Tag<
        [DynamicallyAccessedMembers(
            DynamicallyAccessedMemberTypes.PublicFields
                | DynamicallyAccessedMemberTypes.NonPublicFields
        )]
    T
    >()
        where T : struct
    {
        T tag = default;
        return World?.SetComponent<T>(this, ref tag, out _) ?? ResultCode.InvalidState;
    }

    /// <summary>
    /// Determines whether this instance has component.
    /// </summary>
    /// <typeparam name="T"></typeparam>
    /// <returns>
    ///   <c>true</c> if this instance has component; otherwise, <c>false</c>.
    /// </returns>
    public readonly bool Has<
        [DynamicallyAccessedMembers(
            DynamicallyAccessedMemberTypes.PublicFields
                | DynamicallyAccessedMemberTypes.NonPublicFields
        )]
    T
    >()
    {
        return World?.HasComponent<T>(this) ?? false;
    }

    /// <summary>
    /// Gets the component by reference.
    /// <para>
    /// Warning: This function does not do entity validity check. Please use <see cref="Valid"/> before use this function.
    /// </para>
    /// </summary>
    /// <typeparam name="T"></typeparam>
    /// <returns></returns>
    public readonly ref T Get<
        [DynamicallyAccessedMembers(
            DynamicallyAccessedMemberTypes.PublicFields
                | DynamicallyAccessedMemberTypes.NonPublicFields
        )]
    T
    >()
    {
        return ref World!.GetComponent<T>(this);
    }

    /// <summary>
    /// Updates the component of type <typeparamref name="T"/> associated with the current entity.
    /// </summary>
    /// <remarks>This method applies the provided <paramref name="updateAction"/> directly to the stored
    /// component by reference, so no copy is made. If the entity does not have the specified component, the
    /// method does nothing. A <see cref="ComponentChangedEvent{T}"/> is raised afterwards, same as <see cref="Set{T}(ref T)"/>.
    /// The action must not add, remove, sort or trim components of type <typeparamref name="T"/> or dispose
    /// entities, since that can move the component and its later changes would be lost.</remarks>
    /// <typeparam name="T">The type of the component to update.</typeparam>
    /// <param name="updateAction">An action that mutates the current component of type <typeparamref name="T"/> in place.</param>
    public readonly void Update<
        [DynamicallyAccessedMembers(
            DynamicallyAccessedMemberTypes.PublicFields
                | DynamicallyAccessedMemberTypes.NonPublicFields
        )]
    T
    >(RefAction<T> updateAction)
    {
        var world = World;
        if (world != null && updateAction != null && world.HasComponent<T>(this))
        {
            updateAction(ref world.GetComponent<T>(this));
            world.NotifyComponentChanged<T>(this);
        }
    }

    /// <summary>
    /// Updates the component in place with data from the caller. Unlike <see cref="Update{T}"/> the action
    /// does not need to capture the data, so with a <see langword="static"/> lambda nothing is allocated:
    /// <code>entity.Update(speed, static (ref Motor motor, float value) => motor.Speed = value);</code>
    /// </summary>
    /// <remarks>If the entity does not have the component, the method does nothing. A
    /// <see cref="ComponentChangedEvent{T}"/> is raised afterwards. The action must not add, remove, sort or
    /// trim components of type <typeparamref name="T"/> or dispose entities, since that can move the
    /// component and its later changes would be lost.</remarks>
    /// <typeparam name="T">The type of the component to update.</typeparam>
    /// <typeparam name="TState">The type of the data. Use a tuple for several values.</typeparam>
    /// <param name="state">The data passed to <paramref name="updateAction"/>.</param>
    /// <param name="updateAction">An action that mutates the component in place.</param>
    public readonly void Update<
        [DynamicallyAccessedMembers(
            DynamicallyAccessedMemberTypes.PublicFields
                | DynamicallyAccessedMemberTypes.NonPublicFields
        )]
    T,
        TState
    >(TState state, RefAction<T, TState> updateAction)
    {
        var world = World;
        if (world != null && updateAction != null && world.HasComponent<T>(this))
        {
            updateAction(ref world.GetComponent<T>(this), state);
            world.NotifyComponentChanged<T>(this);
        }
    }

    /// <summary>
    /// Attempts to retrieve a component of the specified type associated with the current entity.
    /// </summary>
    /// <remarks>This method checks if the current entity has a component of the specified type and retrieves
    /// it if available.</remarks>
    /// <typeparam name="T">The type of the component to retrieve.</typeparam>
    /// <param name="component">When this method returns, contains the component of type <typeparamref name="T"/> if found; otherwise, the
    /// default value for the type.</param>
    /// <returns><see langword="true"/> if the component of type <typeparamref name="T"/> is found; otherwise, <see
    /// langword="false"/>.</returns>
    public readonly bool TryGet<
        [DynamicallyAccessedMembers(
            DynamicallyAccessedMemberTypes.PublicFields
                | DynamicallyAccessedMemberTypes.NonPublicFields
        )]
    T
    >(out T? component)
    {
        ref var value = ref TryGetRef<T>(out var exists);
        component = exists ? value : default;
        return exists;
    }

    /// <summary>
    /// Gets a reference to the component if the entity has one. Unlike
    /// <see cref="TryGet{T}(out T)"/> this does not copy the component, which matters for large structs.
    /// </summary>
    /// <remarks>
    /// The reference points into the component storage. Do not use it after anything that can move the
    /// components of type <typeparamref name="T"/>: adding or removing one on any entity, disposing an
    /// entity that has one, sorting or trimming them, or disposing the world. The reference may then
    /// silently point to the component of another entity. Call
    /// <see cref="NotifyComponentChanged{T}()"/> after changing the component through it.
    /// </remarks>
    /// <typeparam name="T">The type of the component to retrieve.</typeparam>
    /// <param name="exists">Whether the entity is valid and has the component.</param>
    /// <returns>The component, or a null reference that must not be accessed when
    /// <paramref name="exists"/> is <see langword="false"/>.</returns>
    public readonly ref T TryGetRef<
        [DynamicallyAccessedMembers(
            DynamicallyAccessedMemberTypes.PublicFields
                | DynamicallyAccessedMemberTypes.NonPublicFields
        )]
    T
    >(out bool exists)
    {
        var world = World;
        exists = world != null && world.HasComponent<T>(this);
        if (!exists)
        {
            return ref Unsafe.NullRef<T>();
        }
        return ref world!.GetComponent<T>(this);
    }

    /// <summary>
    /// Gets the component index in storage.
    /// </summary>
    /// <typeparam name="T"></typeparam>
    /// <returns></returns>
    public readonly int GetIndex<
        [DynamicallyAccessedMembers(
            DynamicallyAccessedMemberTypes.PublicFields
                | DynamicallyAccessedMemberTypes.NonPublicFields
        )]
    T
    >()
    {
        var world = World!;
        return world.HasAnyComponent<T>() ? world.GetComponentManager<T>()!.GetIndex(this) : -1;
    }

    /// <summary>
    /// Removes the component.
    /// </summary>
    /// <typeparam name="T"></typeparam>
    /// <param name="keepSorted">Keeps the order of the rest of components in storage after removing.</param>
    /// <returns></returns>
    public readonly ResultCode Remove<
        [DynamicallyAccessedMembers(
            DynamicallyAccessedMemberTypes.PublicFields
                | DynamicallyAccessedMemberTypes.NonPublicFields
        )]
    T
    >(bool keepSorted = false)
    {
        return World?.RemoveComponent<T>(this, keepSorted) ?? ResultCode.InvalidState;
    }

    /// <summary>
    /// Notifies that a component of type <typeparamref name="T"/> has changed.
    /// </summary>
    /// <remarks>This method sends a <see cref="ComponentChangedEvent{T}"/> to the event bus if the component
    /// of type <typeparamref name="T"/> exists.</remarks>
    /// <typeparam name="T">The type of the component that has changed.</typeparam>
    public readonly void NotifyComponentChanged<
        [DynamicallyAccessedMembers(
            DynamicallyAccessedMemberTypes.PublicFields
                | DynamicallyAccessedMemberTypes.NonPublicFields
        )]
    T
    >()
    {
        World?.NotifyComponentChanged<T>(this);
    }

    /// <summary>
    /// Notifies the system that a component of the specified type has changed for the current entity.
    /// </summary>
    /// <remarks>This method informs the associated <see cref="World"/> instance, if available, about the
    /// change in the specified component. Ensure that the <see cref="World"/> property is not null before calling this
    /// method.</remarks>
    /// <typeparam name="T">The type of the component that has changed.</typeparam>
    /// <param name="component">The component instance that has changed.</param>
    public readonly void NotifyComponentChanged<
        [DynamicallyAccessedMembers(
            DynamicallyAccessedMemberTypes.PublicFields
                | DynamicallyAccessedMemberTypes.NonPublicFields
        )]
    T
    >(T component)
    {
        World?.NotifyComponentChanged<T>(this);
    }
    #endregion

    #region Operator

    public static bool operator ==(Entity a, Entity b) => a.Equals(b);

    public static bool operator !=(Entity a, Entity b) => !a.Equals(b);

    #endregion

    #region Object

    public override bool Equals(object? obj)
    {
        return obj is Entity entity && Equals(entity);
    }

    public override readonly int GetHashCode() => Id;

    public override readonly string ToString() => $"{nameof(Entity)} {World?.Id}:{Id}";

    #endregion

    #region Event Bus
    /// <summary>
    /// Sends an event
    /// </summary>
    /// <typeparam name="TMessage"></typeparam>
    /// <param name="message"></param>
    public readonly void Send<TMessage>(in TMessage message)
    {
        World?.Send(message);
    }

    /// <summary>
    /// Register an event callback
    /// </summary>
    /// <typeparam name="TMessage"></typeparam>
    /// <param name="action"></param>
    public readonly Subscription Register<TMessage>(Action<World, TMessage> action)
    {
        return World!.Register(action);
    }
    #endregion

    #region Dispose
    /// <summary>
    /// Performs application-defined tasks associated with freeing, releasing, or resetting unmanaged resources.
    /// </summary>
    public void Dispose()
    {
        var world = World;
        if (world?.HasEntity(Id, Generation) ?? false)
        {
            ECSEventBus.Send(world, new EntityBeforeDisposeEvent(this));
            ECSEventBus.Send(world, new EntityDisposingEvent(this));
            Generation = default;
            Id = 0;
        }
    }

    public bool Equals(Entity other)
    {
        return other.Id == Id
            && other.Generation == Generation
            && other.WorldGeneration == WorldGeneration;
    }
    #endregion
}
