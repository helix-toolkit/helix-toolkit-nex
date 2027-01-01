```markdown
# HelixToolkit.Nex.Engine

HelixToolkit.Nex.Engine is a powerful 3D graphics engine implemented in C# that leverages the Vulkan API for high-performance rendering. It provides a comprehensive set of tools for building and managing 3D scenes, including camera control, lighting, and mesh management. The engine is designed to be modular and extensible, making it suitable for a wide range of applications from games to simulations.

## Overview

HelixToolkit.Nex.Engine is a core component of the HelixToolkit.Nex suite, responsible for managing the rendering pipeline and scene graph. It integrates with the Vulkan API to provide efficient GPU-based rendering and supports advanced features such as:
- Reverse-Z projection matrices for improved depth precision.
- Forward Plus light culling for efficient lighting calculations.
- GPU-based frustum and instance culling for performance optimization.
- An Entity Component System (ECS) architecture for flexible scene management.
- A Render Graph for managing the execution order of rendering nodes.

## Key Types

| Type                          | Description                                                                     |
| ----------------------------- | ------------------------------------------------------------------------------- |
| `Engine`                      | The main coordinator for the 3D rendering engine.                               |
| `RenderContext`               | Holds per-viewport state such as window size and camera parameters.             |
| `WorldDataProvider`           | Provides scene data to the engine, managing ECS-to-GPU data pipelines.          |
| `FirstPersonCameraController` | A camera controller for first-person navigation.                                |
| `WalkaroundCameraController`  | A specialized first-person camera controller with inverted controls.            |
| `OrbitCameraController`       | A camera controller for orbiting around a target point. Zooms orthographic cameras by `Width`. |
| `PanZoomCameraController`     | A camera controller for panning and zooming, suitable for orthographic views.   |
| `TurntableCameraController`   | A camera controller for turntable-style rotation around a fixed axis. Zooms orthographic cameras by `Width`. |
| `Camera`                      | Base class for camera implementations, supporting view and projection matrices. |
| `OrthographicCamera`          | A camera with an orthographic projection.                                       |
| `PerspectiveCamera`           | A camera with a perspective projection.                                         |
| `DirectionalLightInfo`        | Represents a directional light in the scene.                                    |
| `RangeLightInfo`              | Represents a point or spot light in the scene.                                  |
| `DirectionalLightNode`        | Represents a directional light node in the scene graph.                         |
| `PointLightNode`              | Represents a point light node in the scene graph.                               |
| `SpotLightNode`               | Represents a spotlight node in the scene graph.                                 |
| `ShaderHotReload`             | Applies changes to the GLSL source files while the application runs. Enabled by `EngineBuilder.WithShaderHotReload()`. |
| `EngineBuilder`               | Fluent builder for creating and configuring an `Engine` instance.               |
| `BillboardData`               | Manages billboard entities and their data for rendering.                        |
| `DynamicMeshDrawData`         | Represents dynamic mesh draw data.                                              |
| `BillboardNode`               | Represents a node in the scene graph that contains billboard geometry.          |
| `CameraExtensions`            | Provides extension methods for camera operations, such as focusing on targets.  |
| `DrawStreamBase`              | Abstract base class for managing GPU draw streams with material grouping.       |
| `PointDrawStream`             | Manages point draw commands for rendering point clouds.                         |
| `PointDrawStreamRegistry`     | Registry for managing point draw streams.                                       |
| `MeshDrawStream`              | Manages mesh draw commands, supporting dynamic and static data handling.        |
| `MeshDrawStreamRegistry`      | Registry for managing mesh draw streams.                                        |
| `LineDrawStream`              | Manages line draw commands, supporting dynamic and static data handling.        |
| `LineDrawStreamRegistry`      | Registry for managing line draw streams.                                        |
| `PickingRegistry`             | Manages picking handlers for different geometry types.                         |
| `SkinningData`                | Collects skinned and morphed meshes each frame, uploads joint matrices when world transforms change and morph weights when they change, and prepares the deformation dispatches. |

## Usage Examples

### Creating and Initializing the Engine

```csharp
using var engine = EngineBuilder.Create(context)
    .WithDefaultNodes()
    .Build();

var viewport = engine.CreateRenderContext();
viewport.Initialize();
var worldData = engine.CreateWorldDataProvider();
worldData.Initialize();

// In game loop (BeginFrame is required once per frame before rendering):
engine.BeginFrame();
viewport.WindowSize = new Size(width, height);
viewport.CameraParams = camera.ToCameraParams(aspectRatio);
engine.Render(viewport, worldData);
```

### Editing Shaders While the Application Runs

```csharp
using var engine = EngineBuilder.Create(context)
#if DEBUG
    .WithShaderHotReload() // or pass the path of the HelixToolkit.Nex.Shaders project
#endif
    .WithDefaultNodes()
    .Build();

// Optional: show the outcome in the UI
engine.ShaderHotReload?.Reloaded += report => status = report.Succeeded ? "OK" : "Shader error, see log";
```

Save a `.glsl` file of `HelixToolkit.Nex.Shaders`, and the next `BeginFrame()` rebuilds the pipelines that use it, directly or through an include. If a shader does not compile, the error is logged and the previous pipelines stay in use until the file is fixed.

- Some errors are only found when the driver creates the pipeline, after the previous one was replaced, for example a varying that the vertex shader does not write. The pass then renders incorrectly until the file is fixed. Set `VulkanContextConfig.TerminateOnValidationError` to `false` while editing, so that such an error does not end the application.
- A file that another application has locked is reloaded as soon as it can be read.
- Without a path, the project is searched in the parent directories of the application. If it is not found, a warning is logged and the embedded shaders are used.
- The fields of `@code_gen` structs have a generated C# counterpart. Changing them logs a warning, because the application must be rebuilt.
- GLSL that is passed as a C# string, such as custom material code, is not watched.
- Custom `RenderNode`s and `PostEffect`s that use the built-in shader files must override `OnReloadShaders()`. A custom `PBRMaterial` that changes the pipeline descriptions in `OnCreate` must override `OnReloadPipelines()`.
- Compilation blocks the frame. Changing a header that the PBR shaders include takes the longest.

### Using a First-Person Camera Controller

```csharp
var camera = new PerspectiveCamera
{
    Position = new Vector3(0, 0, 10),
    Target = Vector3.Zero
};
var controller = new FirstPersonCameraController(camera)
{
    LookSensitivity = 0.005f,
    MoveSpeed = 10f,
    InvertX = false,
    InvertY = false
};

// Update loop
controller.SetMovementInput(forward: true);
controller.Update(deltaTime);
```

### Using a Walkaround Camera Controller

```csharp
var camera = new PerspectiveCamera
{
    Position = new Vector3(0, 0, 10),
    Target = Vector3.Zero
};
var controller = new WalkaroundCameraController(camera);

// Update loop
controller.SetMovementInput(forward: true);
controller.Update(deltaTime);
```

### Picking Objects in the Scene

Synchronous picking via the `RenderContext.Pick`/`TryPick` extension methods samples the entity-id
texture directly and **stalls the CPU** until the GPU result is ready. Use it for low-frequency picks.

```csharp
// Returns a PickingResult? (null when nothing was hit).
var pickingResult = renderContext.Pick(mouseX, mouseY);
if (pickingResult is { } hit)
{
    Console.WriteLine($"Picked entity ID: {hit.Entity.Id}");
}

// Or the Try-pattern overload:
if (renderContext.TryPick(mouseX, mouseY, out var result))
{
    Console.WriteLine($"Picked entity ID: {result.Entity.Id}");
}
```

For per-frame picking without a CPU stall, use the engine's asynchronous request, which delivers the
result through a callback on a later frame:

```csharp
engine.CreatePickingRequest(renderContext, new Vector2(mouseX, mouseY), response =>
{
    if (response.TryGetPickingResult(out var result))
    {
        Console.WriteLine($"Picked entity ID: {result.Entity.Id}");
    }
});
```

Every accepted request gets its own id (`PickingResponse.RequestId`), unique across all viewports. A request is rejected if it is outside the viewport, or if `GraphicsSettings.MaxRequestsPerFrame` (64) requests already wait for the viewport to be rendered. It then returns `RenderContext.InvalidPickingRequestId`, and its callback never runs. Neither does the callback of a request that can no longer be answered, for example because its viewport was disposed, skipped or has become smaller. If a viewport is rendered more than once per frame, accepted requests beyond that number are answered one frame later. A callback may create new requests.

### Tracing the Engine State

Each engine records its state to its own tracer while tracing is enabled, which can happen at any time. The
next `BeginFrame` picks it up.

```csharp
TracerFactory.Configuration.MaxEntries = 10_000; // Unlimited by default, set before the first trace
TracerFactory.Enable();
// ... render some frames ...
foreach (var entry in TracerFactory.GetTracer($"Engine-{engine.Id}").GetTraceEntries())
{
    Console.WriteLine(entry);
}
```

| Kind | Names |
|---|---|
| Scopes | `BeginFrame`, `WaitForGpu`, `RenderOffscreen`, `Submit` |
| Values, each `BeginFrame` | `FrameIndex`, `Frame.Id`, `Frame.Time` (ms), `PendingPickings` |
| Values, each `RenderOffscreen` | `World.FrameId`, `World.DeltaTime` (ms) |
| Values, each `Submit` | `RecordedPickings` |
| Markers | `RenderFailed`, `SubmitFailed`, `NothingSubmitted` |

A `Frame.Id` that repeats while `FrameIndex` advances means that several viewports share a displayed frame.

### Creating Billboards

```csharp
var billboard = engine.CreateBillboard(
    BuildinFontAtlas.Default,
    "Hello World",
    12f,
    new Color4(1, 1, 1, 1),
    background: new Color4(0, 0, 0, 0.5f),
    cullDistance: 100f
);
```

### Focusing the Camera on a Target

```csharp
camera.FocusOn(new Vector3(0, 0, 0), 10f);
```

## Architecture Notes

- **Bone skinning**: `EngineBuilder` adds `SkinningNode` to the default pipeline right after
  `PrepareNode`. `WorldDataProvider` updates `SkinningData` after the scene transforms and before
  the mesh draw streams, so joint matrices reflect the current frame and new skinned buffers are
  referenced by the draw commands in the same frame. `MeshNode.Skinning` assigns skinning to a mesh.
  CPU pick positions on skinned meshes are resolved against the skinned triangle.
- **Morph targets**: `MeshNode.Morphing` assigns morph target weights to a mesh. `SkinningData`
  dispatches morphed meshes through the same `SkinningNode` pass (morph targets, then skinning), and
  CPU pick positions are resolved against the morphed triangle.

- **Point compute**: `PointCloudNode.Compute` assigns a `PointCompute`. `WorldDataProvider` prepares its
  work before the point draw streams, and `PointComputeNode` (always in the pipeline) runs it once per
  displayed frame, however many viewports show the points.

- **Entity Component System (ECS):** The engine uses the custom `HelixToolkit.Nex.ECS` framework, allowing for flexible and efficient scene management.
- **Render Graph:** The engine employs a Render Graph to manage the execution order of rendering nodes, ensuring optimal performance and resource management.
- **Reverse-Z Projection:** The engine uses reverse-Z projection matrices to improve depth buffer precision, reducing artifacts in large scenes.
- **Forward Plus Lighting:** Forward Plus light culling is used to efficiently manage lighting calculations, supporting a large number of dynamic lights.
- **Integration with Vulkan:** The engine is built on top of the Vulkan API, providing low-level access to GPU resources and enabling high-performance rendering.

## Recent Additions

### Compute Shaders for Point Clouds

- `PointCloudNode.Compute` moves and recolors the points of a cloud on the GPU with custom GLSL code. See the README of HelixToolkit.Nex.Rendering and the effects of the sample `Samples/Integration/Points` (`PointEffects.cs`).
- `ResourceManager.PointComputeManager` caches the pipelines. Register your own `IPointComputeManager` as a service to replace it.

### Frame Shared by Several Viewports (breaking)

- `Engine.Frame` identifies the displayed frame. `BeginFrame()` always starts a new one. `BeginFrame(TimeSpan)` only does so if the composition time is newer, so viewports that a UI host renders separately share a frame.
- `WorldDataProvider.FrameId` advances once per displayed frame, however many viewports render the world. `DeltaTime` is the time between two frames of the world, limited by `MaxDeltaTime` (default 0.1 s). A provider belongs to one engine.
- `WorldDataProvider.Update()` is now `Update(in FrameInfo frame)`. The engine calls it; pass `default` or `engine.Frame` if you call it yourself.

### Engine State Tracing

- While tracing is enabled, every engine records its state to the tracer `Engine-{Id}`. See [Tracing the Engine State](#tracing-the-engine-state).

### Point Picking (behavior change)

- `PickingResult.WorldPosition` of a picked point is now the picked point in world space. It was one of the first two points of the cloud, in local space. `PickingResult.InstanceId` is the index of the point.

### Line Picking (behavior change)

- `PickingResult.WorldPosition` of a picked line is now the point of the segment that is nearest to the ray, in world space. It was a point of the ray, and the world transform of the node was ignored.

### Engine-Owned Resources

- Every engine owns its geometries, materials and instancings. Events about them are now published to the channel of the engine, `Engine.Events`, instead of `EventBus.Instance`, so other engines in the process do not see them (issues #182, #185).
- Mesh draw streams rebuild when the shared static index buffer is packed again (`IStaticMeshIndexData.LayoutVersion`), so no draw keeps a stale `FirstIndex` (issue #181).
- Every engine has an id, `Engine.Id`, which is logged when the engine is created. It is part of the channel name (`Engine-1`), and the log message about a failed event handler names the channel.

### First-Person Strafe Direction (behavior change)

- `FirstPersonCameraController` and `WalkaroundCameraController` strafed left for `right` and right for `left`. `SetMovementInput` now moves in the named direction. Code that swapped the two flags to compensate must be adjusted.

### Mesh Bounds of a Subtree (behavior change)

- `Node.GetMeshBound()` measures the meshes of the node and its descendants. It used to measure every mesh in the world, whichever node it was called on.

### Pan Sensitivity (behavior change)

- `PanSensitivity` of the orbit, turntable and pan/zoom controllers now scales panning for perspective and orthographic cameras (issue #113). The default changed to `1`, which keeps the panned point under the cursor as before. Code that set small values such as `0.01`, which had no effect until now, must be adjusted.

### Ring-Slot Safety for World Data

- **Draw streams (issue #176)**: incremental draw updates no longer write the GPU ring slot that submits in flight may still read. They advance the ring and patch the new slot with every draw changed since that slot was last written (or re-upload all draws if the slot predates the last rebuild).
- **Geometries that change their size**: meshes with dynamic geometry, lines and points are drawn with the new number of indices or vertices in the frame that uploads them. Assigning the geometry to the node again is not needed anymore.
- **`SceneState`** (node infos): partial updates follow the same scheme, using a CPU copy of the node infos. A full upload no longer idles the GPU (`WaitAll`) to rewrite every slot.
- **Mesh infos**: a changed geometry only updates its own mesh info, in a ring slot that is not in use. The engine does not wait for the GPU anymore.
- **Static mesh indices**: the shared index buffer is replaced instead of overwritten when its layout changes. Viewports that are already recorded keep their indices, and the engine does not wait for the GPU.
- All of them except the static mesh indices rely on the fence-retired `RingElementBuffer<T>` (HelixToolkit.Nex.Graphics), so any number of `RenderOffscreen` calls per `Submit` is safe.

### Updates to Camera Controllers

- Added `FocusOn(Vector3 target, float? distance = null)` method to `ICameraController` and all implementing classes (`FirstPersonCameraController`, `OrbitCameraController`, `PanZoomCameraController`, `TurntableCameraController`) to re-center the camera on a new target point and optionally adjust the distance.

### New `CameraExtensions` Class

- Provides extension methods for focusing cameras on specific targets or bounding volumes, enhancing usability for camera manipulation.

### Changes in `MeshDrawStream`

- Introduced `DrawStreamType` and `DrawStreamVariants` to replace `DrawStreamCategory`.
- `MeshDrawStream` now uses `DrawStreamType` and `DrawStreamVariants` for entity-to-slot lookup.
- Improved handling of dynamic data with `RingElementBuffer`.

### Enhancements in `MeshDrawStreamRegistry`

- Streams are now organized by `DrawStreamType` and `DrawStreamName`.
- Improved stream management and lookup efficiency.

### New Methods in `Engine`

- `ProcessEvents()`: Processes pending events in the engine's event bus.
- `BeginFrame(TimeSpan compositionTime)`: For hosts that render and submit each viewport separately. Calls with the same time belong to the same displayed frame.
- `Frame`: The current displayed frame (`FrameInfo`). `FrameIndex` counts `BeginFrame` calls instead.
- `BeginFrame()`: Prepares the engine for a new frame (frame pacing and picking readback). Must be called once per frame before rendering; `Submit` throws if it was not called.
- `Submit(ICommandBuffer commandBuffer, in TextureHandle present)`: Submits a command buffer for execution on the GPU.
- `Submit(ICommandBuffer commandBuffer, in TextureHandle present, KeyedMutexSyncInfo syncInfo)`: Submits a command buffer with synchronization information.
- `WaitForLastSubmit()`: Waits for the current frame's submission without draining older in-flight frames.
- `CreatePickingRequest(RenderContext context, Vector2 coord, Action<PickingResponse> responseCallback)`: Creates an asynchronous picking request.

### New Overloads for `RenderOffscreen`

- `RenderOffscreen(RenderContext renderContext, IRenderDataProvider dataProvider, TextureHandle target)`: Executes the render graph into an offscreen target without presenting.
- `RenderOffscreen(RenderContext renderContext, IRenderDataProvider dataProvider, string targetName)`: Executes the render graph into an offscreen target specified by name, without presenting.

### `EngineBuilder` Enhancements

- `RenderToCustomTarget(Format targetFormat)`: Configures the engine to render to a custom target format.
- Improved interop support with `WithWpf()` and `WithWinUI()` methods for WPF and WinUI applications.
- New methods for enabling specific rendering features: `WithBillBoard()`, `WithTransparent(TransparentMode mode)`, `WithFXAA()`, `WithSMAA()`, `WithBloom()`, `WithFPS()`.
- Added `WithSSAO(SsaoQuality quality = SsaoQuality.Medium)`: Registers a single `SsaoPostEffect` into the `PostEffectsNode`, unless an effect named `"SsaoPostEffect"` is already present.
- Added `WithEnvironment()`: Enables the environment-map (skybox) background by registering an `EnvironmentMapNode` into the default pipeline.
- Added `WithSkyAtmosphere()`: Registers a `SkyAtmosphereNode` that draws a dynamic sky atmosphere once `RenderContext.SkyAtmosphere.Enabled` is set, replacing the environment-map background while enabled, plus a `SkyAtmosphereIblNode` that bakes the sky into a cubemap for PBR image-based lighting.
- Added `WithCrossSection()`: Cuts the scene with up to 4 planes per viewport (`RenderContext.CrossSection`) and fills the cuts of closed opaque meshes with stencil caps. The side the plane normal points to is kept: `viewport.CrossSection.SetPlanes(new Plane(-Vector3.UnitZ, 0));`. Opt out per mesh with `MeshNode.Clippable`, or `MeshNode.HasCrossSectionCap` for open meshes. See the sample `Samples/Integration/CrossSection`. Picking a cap returns `PickedGeometryType.CrossSectionCap`.
- Added `WithStencilBuffer()`: The scene depth buffer only has a stencil aspect if a node or post effect of the engine returns `true` from `RequiresStencil`. Call this if such a feature is added after the build.
- Added `WithShadowMap()`: Registers a `ShadowMapNode` that renders cascaded shadow maps for one directional light. Configure per viewport via `RenderContext.ShadowMap` (enabled by default once the node is present). Opaque meshes cast shadows unless `MeshNode.CastShadow` / `MeshDrawInfo.CastShadow` is `false`.

```csharp
using var engine = EngineBuilder.Create(context)
    .WithDefaultNodes()
    .WithShadowMap()
    .Build();
viewport.ShadowMap.MaxDistance = 50f;
groundNode.CastShadow = false; // receives shadows only
```

### `OrbitCameraController` and `TurntableCameraController` Enhancements

- Orthographic zoom: with an `OrthographicCamera`, zooming now scales `OrthographicCamera.Width` (clamped to the new `MinOrthoWidth`/`MaxOrthoWidth` on both controllers) instead of the orbit radius, which had no visible effect on an orthographic view. Zoom toward the picked point shifts the target within the view plane only, so the camera keeps its depth and never passes the geometry being zoomed toward (this also applies to `PanZoomCameraController`, which previously moved the target by the full 3D offset). `Reset()` restores the initial width. This matches `PanZoomCameraController`.

### Buffer Management Updates

- Replaced `ElementBuffer` with `RingElementBuffer` for `MeshDrawData` and `RangeLightData` to improve buffer management and performance.
- `RingElementBuffer` allows for efficient handling of dynamic data by rotating through buffer slots, minimizing GPU stalls.

### Light Data Management

- Updated `DirectionalLightData` and `RangeLightData` to use `RingFixSizeBuffer` and `RingElementBuffer` respectively, improving resource management and update efficiency.
- `DirectionalLightData` implements `IDirectionalLightData` and keeps a CPU copy of the uploaded lights (`Lights`), used to fit the shadow cascades. `WorldDataProvider.DirectionalLights` now returns `IDirectionalLightData`.

### New `PointDrawStream` and `PointDrawStreamRegistry`

- Introduced `PointDrawStream` for managing point draw commands, replacing the removed `PointCloudData`.
- `PointDrawStreamRegistry` manages point draw streams, organizing them by `DrawStreamType` and `DrawStreamName`.

### New `LineDrawStream` and `LineDrawStreamRegistry`

- Introduced `LineDrawStream` for managing line draw commands, supporting dynamic and static data handling.
- `LineDrawStreamRegistry` manages line draw streams, organizing them by `DrawStreamType` and `DrawStreamName`.

### New Light Nodes

- `DirectionalLightNode`, `PointLightNode`, and `SpotLightNode` added to represent light sources in the scene graph, allowing for more intuitive scene management and light manipulation.

### Renaming of Light Components

- `DirectionalLightComponent` has been renamed to `DirectionalLightInfo`.
- `RangeLightComponent` has been renamed to `RangeLightInfo`.

### Updated `DrawStreamBase`

- `Barrier(ICommandBuffer cmdBuf, BarrierPreset preset, bool force)` method now includes a `BarrierPreset` parameter for more flexible barrier configuration.
- Improved handling of instancing updates with event subscriptions for `InstancingUpdatedEvent`.

### ECS Component Interface Update

- Updated ECS component handling to use `IComponents<T>` interface for better abstraction and flexibility.

### New `PickingRegistry` Class

- Introduced `PickingRegistry` to manage picking handlers for different geometry types, allowing for extensible and customizable picking logic.
- Default handlers for mesh, point, line, and billboard geometries are registered by default.

### New Event in `Engine`

- `OnViewportHovering`: An event that is triggered when the viewport is hovered, providing a `PickingResponse`.

### Updates to `LineDrawStream`

- Added `TextureId`, `SamplerId`, and `RenderSpace` properties to `LineDrawStream` and `LineNode` for bindless texture and sampler support, and to specify whether line thickness is interpreted in screen space or world space.
- Added `Cap`, `Join`, and `MiterLimit` properties to `LineNode`; `LineDrawStream` copies them into the `LineCap`, `LineJoin`, and `MiterLimit` fields of the GPU `LineDraw` record. Consecutive segments whose shared vertex is identical are joined (miter by default).

### Updates to `PointDrawStream`

- Added `RenderSpace` property to `PointDrawStream` and `PointCloudNode` to specify whether point size is interpreted in screen space or world space.

### Codebase Updates

- Updated target framework to .NET 10.0 for improved performance and feature set.
- Simplified ECS component updates using lambda expressions for `Entity.Update<T>()` calls.
```
