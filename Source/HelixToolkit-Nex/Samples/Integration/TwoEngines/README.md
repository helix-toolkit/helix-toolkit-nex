# Two Engines

Two engines in one process, each with its own graphics context, geometries, materials, world and window.
The scenes change geometry, materials and instancing all the time. These changes travel over the event
channel of the engine (`engine.Events`), so the engines do not see each other's changes.

## Run

```
dotnet run --project Samples/Integration/TwoEngines               # both engines on the main thread
dotnet run --project Samples/Integration/TwoEngines -- --threads  # one render thread per engine
```

Press **T** to switch between the two modes, **Esc** to quit. The window titles show the frame rates.

## Self-check

```
dotnet run --project Samples/Integration/TwoEngines -- --test [frames] [rounds]
```

Draws each scene alone, then both together, and compares every frame. The exit code is the number of
failed checks. The cases are:

- both engines on one thread;
- one thread per engine;
- one thread per engine, while a third thread dispatches the events of both without a pause;
- one engine disposed while the other continues.

## Rules for one thread per engine

- Use an engine, its context, world and resources only on its own render thread.
- Create and dispose the engines one after the other, not at the same time.
- Handle window events on the main thread and hand over the results, such as a new size.
- Subscribe to `engine.Events`; its handlers run on the render thread of that engine. Every engine also
  dispatches `EventBus.Instance`, so those handlers may run on the render thread of any engine.
