# HelixToolkit.Nex

HelixToolkit.Nex is a powerful 3D graphics engine implemented in C# that leverages the Vulkan API. It is designed to provide high-performance rendering capabilities, supporting advanced features such as Reverse-Z projection matrices, Forward Plus light culling, and GPU-based frustum and instance culling. The engine is built on its own custom Entity Component System (ECS) architecture (`HelixToolkit.Nex.ECS`), and it manages rendering through a Render Graph for optimal execution order.

## Overview

HelixToolkit.Nex is part of the HelixToolkit suite, focusing on providing a robust and efficient 3D rendering engine. Key concepts include:
- **Reverse-Z Projection**: Enhances depth precision by reversing the depth buffer range.
- **Forward Plus Lighting**: Efficiently manages a large number of lights using a tiled light culling approach.
- **GPU-Based Culling**: Offloads frustum and instance culling to the GPU for improved performance.
- **Entity Component System (ECS)**: Uses the custom `HelixToolkit.Nex.ECS` framework for flexible and efficient entity management.
- **Render Graph**: Organizes rendering tasks into a directed acyclic graph to optimize execution order.

## Key Types

| Type                   | Description                                                                         |
| ---------------------- | ----------------------------------------------------------------------------------- |
| `DebugLogger`          | Logger that writes messages to the debug output window when a debugger is attached. |
| `DebugLoggerFactory`   | Factory for creating `DebugLogger` instances.                                       |
| `IServiceScopeFactory` | Interface for creating service scopes.                                              |
| `ServiceCollection`    | Implementation of `IServiceCollection` for managing service descriptors.            |
| `ServiceDescriptor`    | Describes a service with its type, implementation, and lifetime.                    |
| `ServiceLifetime`      | Enum defining service lifetimes: Singleton, Scoped, Transient.                      |
| `ServiceProvider`      | Provides services and manages their lifetimes.                                      |
| `Disposer`             | Utility for disposing `IDisposable` objects and setting references to null.         |
| `DoubleKeyDictionary`  | Dictionary supporting two keys for each value.                                      |
| `EventBus`             | Thread-safe event bus for publishing and subscribing to events.                     |
| `EventChannel`         | Isolated, thread-safe stream of events, for example of one engine.                  |
| `EventDelivery`        | Enum defining the thread on which an event handler runs.                            |
| `FastList`             | List implementation with direct access to the underlying array.                     |
| `Handle`               | Type-safe handle with generational versioning to prevent the ABA problem.           |
| `HxDebug`              | Provides debugging and assertion utilities.                                         |
| `IdHelper`             | Manages unique ID generation and recycling.                                         |
| `Initializable`        | Interface and base class for objects requiring initialization and cleanup.          |
| `Limits`               | Defines various engine limits, such as max entity and instance counts.              |
| `LogManager`           | Manages logger creation and customization.                                          |
| `NativeHelper`         | Helper methods for working with native memory and types.                            |
| `NumericHelpers`       | Provides parsing methods for numeric types from character spans.                    |
| `ObjectPool`           | Manages reusable objects with a maximum capacity.                                   |
| `Pool`                 | Generic object pool with generational handles and thread-safe create, get and destroy. |
| `ResultCode`           | Enum for result codes in graphics operations.                                       |
| `RingBuffer`           | Lock-free single-producer/single-consumer ring buffer.                              |
| `Scope`                | Disposable scope that executes an action on disposal.                               |
| `ShaderStage`          | Enum defining shader pipeline stages.                                               |
| `SystemInfo`           | Provides system and runtime information.                                            |
| `Time`                 | Provides methods for time measurement.                                              |
| `TokenizerHelper`      | Utility for tokenizing strings based on separators and quotes.                      |
| `ITracer`              | Interface for high-performance tracing.                                             |
| `NullTracer`           | Tracer that performs no operations, used when tracing is disabled.                  |
| `PerformanceTracer`    | High-performance tracer with object pooling and thread-safe operations.             |
| `TraceEntry`           | Represents a single trace entry.                                                    |
| `TraceEntryType`       | Enum defining types of trace entries.                                               |
| `TraceEventArgs`       | Event arguments for trace events.                                                   |
| `TraceScope`           | Represents a trace scope, automatically ends when disposed.                         |
| `TraceStatistics`      | Provides statistics for trace entries.                                              |
| `TracerConfiguration`  | Configuration settings for tracer instances.                                        |
| `TracerFactory`        | Factory for creating and managing tracer instances.                                 |

## Updated Limits

The `Limits` class has been updated to include new constants for managing light culling:

- `MaxLightsPerTileLimit`: The maximum number of lights per tile, constrained to 255 due to byte storage.
- `MaxRangeLightCount`: The maximum number of range lights considered for culling, limited to 65535 due to ushort storage.

## Usage Examples

### Logging with DebugLogger

```csharp
var loggerFactory = new DebugLoggerFactory();
var logger = loggerFactory.CreateLogger("ExampleLogger");

if (logger.IsEnabled(LogLevel.Information))
{
    logger.Log(LogLevel.Information, new EventId(1, "ExampleEvent"), "This is a log message.", null, (s, e) => s);
}
```

### Dependency Injection

```csharp
var services = new ServiceCollection();
services.AddSingleton<IMyService, MyServiceImplementation>();
var serviceProvider = services.BuildServiceProvider();

var myService = serviceProvider.GetRequiredService<IMyService>();
```

### Event Bus

```csharp
var eventBus = new EventBus();
eventBus.Subscribe<MyEvent>(e => Console.WriteLine("Event received!"));

// Publish synchronously
eventBus.Publish(new MyEvent());

// Publish asynchronously
eventBus.PublishAsync(new MyEvent());

// Process async events
eventBus.ProcessEvents();
```

`EventBus.Instance` is shared by the whole process. For independent streams of events, create channels. An event never leaves its channel, and one thread at a time dispatches a channel:

```csharp
using var channel = EventBus.CreateChannel("My channel");
using var subscription = channel.Subscribe<MyEvent>(e => Console.WriteLine("Event received!"));
channel.PublishAsync(new MyEvent());
channel.ProcessEvents();
```

By default a handler runs on the thread that publishes or processes the event. With `EventDelivery.SubscriberThread` it runs only on the thread that subscribed: directly if the event comes from that thread, otherwise the event is handed over. A UI thread handles it automatically, any other thread during its next `ProcessEvents`:

```csharp
// On the UI thread, while the engine renders on its own thread
engine.Events.Subscribe<GeometryUpdatedEvent>(OnGeometryUpdated, EventDelivery.SubscriberThread);
```

Every engine has its own channel, `engine.Events`, which carries the changes of its geometries, materials and instancings (`GeometryUpdatedEvent`, `MaterialPropsUpdatedEvent`, `InstancingUpdatedEvent`). They are no longer published to `EventBus.Instance`. `PublishAsync` drops events whose type has no subscriber yet.

### Tracing

```csharp
TracerFactory.Enable();
var tracer = TracerFactory.GetTracer("MyTracer");

using (tracer.BeginScope("MyOperation"))
{
    // Perform operation
}

tracer.TraceEvent("OperationCompleted", 1.0);
```

### Ending a Trace Scope

```csharp
var tracer = TracerFactory.GetTracer("MyTracer");
long startTicks = Stopwatch.GetTimestamp();
// Perform operation
long endTicks = Stopwatch.GetTimestamp();
tracer.EndScope("MyOperation", "Category", startTicks, endTicks, Environment.CurrentManagedThreadId);
```

### Temporarily Disabling Assertions

While a scope is active, failed assertions are only logged. The scope applies to the whole process, and scopes may overlap, also on different threads. Debug assertion failures resume once all scopes are disposed.

```csharp
using (HxDebug.TemporarilyDisableAsserts())
{
    // Code that should not trigger assertions
}
```

### Replacing a Disposable

`Disposer.Replace` assigns a new object to a reference and disposes the previous one. The replacement is created before the call, so the previous object stays in use if creating the new one throws.

```csharp
MyResource resource = new MyResource();

// The previous resource is disposed after the assignment
Disposer.Replace(ref resource, new MyResource());
```

### Taking a Snapshot of a Pool

`Pool<ObjectType, ImplObjectType>` is thread-safe for creating, getting and destroying objects by handle. Enumerating the pool, using `GetRef` references and `Clear` are not thread-safe. To read all objects while other threads use the pool, take a snapshot with `GetSnapshot`. The snapshot is a copy indexed like the handles, and free slots are `null`:

```csharp
var pool = new Pool<MyMarker, MyObject>();
var handle = pool.Create(new MyObject());

// Safe while other threads create, get and destroy objects
ImplObjectType?[] snapshot = pool.GetSnapshot();
foreach (var obj in snapshot)
{
    if (obj is not null)
    {
        // Use obj
    }
}

pool.Destroy(handle);
```

## Architecture Notes

- **Entity Component System (ECS)**: HelixToolkit.Nex uses its own custom `HelixToolkit.Nex.ECS` framework for efficient entity management, allowing for a flexible and scalable component-based architecture.
- **Render Graph**: The engine employs a Render Graph to manage the execution order of rendering tasks, ensuring optimal performance and resource utilization.
- **Tracing**: High-performance tracing is supported through the `PerformanceTracer` class, which provides detailed insights into application performance with minimal overhead.
- **Dependency Injection**: The engine includes a lightweight dependency injection framework, allowing for easy management of service lifetimes and dependencies.

HelixToolkit.Nex is designed to be modular and extensible, making it suitable for a wide range of 3D graphics applications.

## Target Framework Update

HelixToolkit.Nex now targets .NET 10.0, taking advantage of the latest features and performance improvements available in this version.
