# HelixToolkit.Nex.Graphics

HelixToolkit.Nex.Graphics is a comprehensive 3D graphics engine implemented in C# that leverages the Vulkan API. It provides a robust framework for creating and managing GPU resources, recording and executing command buffers, and performing advanced rendering operations. The package is designed to integrate seamlessly with the HelixToolkit.Nex engine, offering high-performance graphics capabilities for real-time applications.

## Overview

HelixToolkit.Nex.Graphics is a core component of the HelixToolkit.Nex engine, responsible for managing GPU resources and executing rendering operations. It supports advanced graphics features such as asynchronous GPU uploads, command buffer management, and shader module creation. The package is built around a flexible architecture that includes:

- **Reverse-Z Projection**: Utilizes reverse-Z for improved depth precision.
- **Forward Plus Light Culling**: Efficiently manages lighting calculations.
- **GPU-based Culling**: Performs frustum and instance culling on the GPU.
- **Entity Component System (ECS)**: Uses the custom `HelixToolkit.Nex.ECS` framework for efficient entity management.
- **Render Graph**: Manages the execution order of render nodes.

## Key Types

| Type                   | Description                                                                |
| ---------------------- | -------------------------------------------------------------------------- |
| `IAsyncUploadHandle`   | Interface for asynchronous GPU upload operations.                          |
| `AsyncUploadHandle`    | Represents the result of an asynchronous GPU upload operation.             |
| `BufferDesc`           | Describes the properties required to create a GPU buffer.                  |
| `ICommandBuffer`       | Interface for recording GPU commands in a rendering pipeline.              |
| `ComputePipelineDesc`  | Describes the configuration for creating a compute pipeline.               |
| `IContext`             | Interface for creating and managing GPU resources.                         |
| `BufferUsageBits`      | Enum describing buffer usage flags.                                        |
| `TextureDesc`          | Describes the properties required to create a GPU texture.                 |
| `RenderPipelineDesc`   | Represents the configuration for a render pipeline.                        |
| `RenderTargetFormats`  | Formats of the shared scene targets of one engine, including the scene depth format and optional stencil aspect. |
| `ShaderModuleDesc`     | Describes the properties required to create a shader module.               |
| `VertexInput`          | Describes the complete vertex input configuration for a graphics pipeline. |
| `TextureResource`      | Represents a GPU texture resource.                                         |
| `Dependencies`         | Manages dependencies for command buffer submissions.                       |
| `DependencyScope`      | Provides a scoped management for dependencies.                             |
| `ElementBuffer<T>`     | Represents a buffer for storing elements of type `T`.                      |
| `RingElementBuffer<T>` | Ring of `ElementBuffer<T>` slots for per-frame data; reuses a slot only after the submits reading it complete, grows otherwise. |
| `RingFixSizeBuffer<T>` | Ring of single-struct buffers for per-frame or per-view constants; same slot retirement as `RingElementBuffer<T>`. |
| `SubmitTimeline`       | Numbers a context's submits (`IContext.SubmitTimeline`) and reports which have completed on the GPU. |
| `SamplerStateDesc`     | Describes the configuration for a texture sampler.                         |
| `DepthState`           | Describes depth test configuration, including new `ReadOnlyInvZBias`.      |
| `Format`               | Enum describing texture and buffer formats, including new `A_UN8`.         |
| `PipelineStageFlags`   | Enum for backend-agnostic pipeline stage flags for GPU memory barriers.    |
| `AccessFlags`          | Enum for backend-agnostic memory access flags for GPU memory barriers.     |
| `TextureLayout`        | Enum for backend-agnostic image layouts used by image/texture barriers.    |
| `BarrierDescriptor`    | Describes a fully custom GPU memory barrier.                               |
| `BarrierPreset`        | Enum for predefined buffer barrier configurations.                         |
| `ImageTransition`      | Enum for named image/texture layout transitions.                           |
| `KeyedMutexSyncInfo`   | Struct for keyed mutex synchronization, including new semaphore handles.   |
| `ColorWriteMask`       | Flags enum of color channels a pipeline may write, used by `ColorAttachment.WriteMask`. |
| `GpuWaitTimeoutException` | Thrown by `IContext.Wait` and `IContext.WaitAll` when the GPU does not finish within `GraphicsSettings.GpuWaitTimeout`. |

## Usage Examples

### Creating a Buffer

```csharp
var context = /* obtain IContext instance */;
var bufferDesc = new BufferDesc(BufferUsageBits.Vertex, StorageType.Device, IntPtr.Zero, 1024);
context.CreateBuffer(bufferDesc, out var buffer);
```

### Creating a Render Target 2D Texture

```csharp
var renderTarget = context.CreateRenderTarget2D(
    Format.RGBA_UN8,
    1920,
    1080,
    numSamples: 4,
    debugName: "MainRenderTarget"
);
```

### Uploading Data Asynchronously

```csharp
var data = new float[] { /* vertex data */ };
var uploadHandle = context.UploadAsync(buffer.Handle, 0, data, data.Length);
await uploadHandle.WhenCompleted;
```

### Recording Command Buffers

```csharp
var commandBuffer = context.AcquireCommandBuffer();
commandBuffer.BeginRendering(renderPass, framebuffer, dependencies);
commandBuffer.BindRenderPipeline(renderPipeline.Handle);
commandBuffer.Draw(3);
commandBuffer.EndRendering();
context.Submit(commandBuffer);
```

### Discarding a Command Buffer When Recording Fails

`IContext.Discard` abandons a command buffer returned by `AcquireCommandBuffer` without executing it. Use it instead of `Submit` when recording fails. Other threads cannot acquire a command buffer until the acquiring thread submits or discards it.

```csharp
var commandBuffer = context.AcquireCommandBuffer();
try
{
    commandBuffer.BeginRendering(renderPass, framebuffer, dependencies);
    commandBuffer.BindRenderPipeline(renderPipeline.Handle);
    commandBuffer.Draw(3);
    commandBuffer.EndRendering();
}
catch
{
    context.Discard(commandBuffer);
    throw;
}
context.Submit(commandBuffer);
```

### Transitioning Texture Layouts

```csharp
var commandBuffer = context.AcquireCommandBuffer();
bool transitionCreated = commandBuffer.ImageBarrier(textureHandle, ImageTransition.ToShaderReadOnly);
if (!transitionCreated)
{
    // Handle error
}
```

### Transitioning Multiple Textures to Shader Read-Only

```csharp
var commandBuffer = context.AcquireCommandBuffer();
var textures = new TextureHandle[] { texture1.Handle, texture2.Handle };
commandBuffer.TransitionToShaderReadOnly(textures, ShaderStage.FragmentShader);
```

### Creating a Memory Barrier with Presets

```csharp
var commandBuffer = context.AcquireCommandBuffer();
bool barrierCreated = commandBuffer.Barrier(buffer.Handle, BarrierPreset.ComputeWriteToShaderRW, force: true);
if (!barrierCreated)
{
    // Handle error
}
```

### Creating a Custom Memory Barrier

```csharp
var commandBuffer = context.AcquireCommandBuffer();
var descriptor = new BarrierDescriptor(
    PipelineStageFlags.ComputeShader,
    PipelineStageFlags.FragmentShader,
    AccessFlags.ShaderWrite,
    AccessFlags.ShaderRead
);
bool barrierCreated = commandBuffer.Barrier(buffer.Handle, descriptor, force: true);
if (!barrierCreated)
{
    // Handle error
}
```

### Per-Frame Ring Buffers

`RingFixSizeBuffer<T>` and `RingElementBuffer<T>` never overwrite data a submit still in flight may
read. Advance before each write; any number of advances per submit is safe (several viewports
recorded into one command buffer, several views per render). Each advance between two submits keeps
its own slot until the submit it was recorded for completes, so memory grows with the number of
advances per submit. Past 256 slots the ring waits for its oldest slot instead of growing, but only
when that slot belongs to a submit already sent; slots for the submit still being recorded can't be
waited for, so the ring keeps growing. The ring size passed to the constructor
is only the initial size: when the oldest slot is still in flight the ring grows by one slot instead
of overwriting it, so after warm-up advancing allocates nothing.

```csharp
// One slot per view; sized for the common case, grows if more views are culled per submit.
var constants = new RingFixSizeBuffer<CullingConstants>(
    context, (int)GraphicsSettings.MaxFrameInFlight * viewsPerRender, debugName: "CullConst");

foreach (var view in views)
{
    var data = BuildConstants(view);
    constants.AdvanceAndUpdate(ref data);              // never a slot in-flight work reads
    cmd.PushConstants(new MyPC { Constants = constants.GpuAddress }); // read the address after the advance
    // ... dispatch / draw for this view
}
```

Rules:
- Write only the current slot, and only after `Advance` in the same submit. Fetch `Buffer` /
  `GpuAddress` after the last advance that the GPU work should see.
- A slot is tagged with `SubmitTimeline.NextSerial` when the ring leaves it and is reused once that
  submit has completed. Every `IContext.Submit` must call `SubmitTimeline.OnSubmitted` (the Vulkan
  and mock contexts do).
- A reused `RingElementBuffer<T>` slot still holds its last write; a slot added by growth is empty.
  Writers that patch only changed elements track what each slot holds with `CurrentVersion` and
  upload everything when the slot predates their last full upload.
- Expect one slot more than the frames in flight in steady state: a ring cannot tell whether the
  submit being recorded reads the slot it leaves, so it assumes it does. A ring advanced once per
  frame with `MaxFrameInFlight = 2` settles at 3 slots.
- `AdvanceWithCopy` copies on the GPU timeline: patch the new slot with recorded commands
  (`ICommandBuffer.UpdateBuffer`), not host writes, which the copy would overwrite.

### Using RingElementBuffer with State-Based Write

```csharp
var ringBuffer = new RingElementBuffer<float>(context, initialCapacity: 1024, isDynamic: true);
var commandBuffer = context.AcquireCommandBuffer();
var state = new { /* state data */ };
ringBuffer.WriteDynamic(100, state, (ctx, s) => {
    // Write data using ctx and state s
});
```

### Marking a Buffer as Dirty

```csharp
context.MarkDirty(buffer.Handle);
```

### Committing In-Place CPU Writes

```csharp
context.MarkHostWrite(buffer.Handle, offset: 0, size: 256);
```

### Querying Device Limits

```csharp
var maxTexture2D = context.GetMaxImageDimension2D();    // max 2D texture width/height in texels
var maxStorageRange = context.GetMaxStorageBufferRange(); // max storage buffer range in bytes
```

### Waiting for Command Buffer Completion

```csharp
var submitHandle = context.Submit(commandBuffer);
context.Wait(submitHandle, reset: true);
```

### Handling GPU Wait Timeouts

`IContext.Wait` and `IContext.WaitAll` throw `GpuWaitTimeoutException` when the GPU does not finish within `GraphicsSettings.GpuWaitTimeout` (default 10 seconds). Raise the timeout for longer submits, or set it to `Timeout.InfiniteTimeSpan` to wait without a limit. The timeout must be positive or `Timeout.InfiniteTimeSpan`; other values throw `ArgumentOutOfRangeException`.

```csharp
GraphicsSettings.GpuWaitTimeout = TimeSpan.FromSeconds(30);

try
{
    context.WaitAll();
}
catch (GpuWaitTimeoutException ex)
{
    // The GPU may still be running, so its resources were not recycled.
    // The context usually has to be replaced.
    Console.Error.WriteLine(ex.Message);
}
```

### Monitoring Draw and Dispatch Calls

```csharp
var commandBuffer = context.AcquireCommandBuffer();
// Record commands...
uint drawCalls = commandBuffer.DrawCallCount;
uint dispatchCalls = commandBuffer.DispatchCallCount;
```

### Using Debug Labels and Checkpoints

```csharp
var commandBuffer = context.AcquireCommandBuffer();
commandBuffer.PushDebugGroupLabel("RenderPass", new Color4(0.5f, 0.5f, 0.5f, 1.0f));
commandBuffer.SetCheckpointMarker("MidFrame");
commandBuffer.PopDebugGroupLabel();
```

### Clearing Depth Stencil Image

```csharp
var commandBuffer = context.AcquireCommandBuffer();
commandBuffer.ClearDepthStencilImage(textureHandle, depth: 1.0f, stencil: 0);
```

### Managing Dependencies with Scoped Operations

```csharp
var dependencies = new Dependencies();
using (dependencies.PushBufferScoped(bufferHandle))
{
    // Perform operations that require the buffer
}
```

### Enabling/Disabling Color Write for Render Targets

```csharp
var commandBuffer = context.AcquireCommandBuffer();
commandBuffer.SetColorWriteEnabled(c0: true, c1: false, c2: true, c3: false);
```

### Restricting Color Write Channels on a Color Attachment

`ColorAttachment.WriteMask` limits which channels a pipeline may write. It defaults to `ColorWriteMask.All`. Use `ColorWriteMask.None` for an attachment that is bound but intentionally not written, so it keeps its previous contents.

```csharp
var attachment = ColorAttachment.CreateOpaque(Format.RGBA_UN8);
attachment.WriteMask = ColorWriteMask.R | ColorWriteMask.G; // Write only red and green

var passThrough = ColorAttachment.CreateOpaque(Format.RGBA_UN8);
passThrough.WriteMask = ColorWriteMask.None; // Bound, but not written by the pipeline
```

### Setting Cull Mode

```csharp
var commandBuffer = context.AcquireCommandBuffer();
commandBuffer.SetCullMode(CullMode.Back);
```

### Copying Texture to Buffer

```csharp
var commandBuffer = context.AcquireCommandBuffer();
commandBuffer.CopyTextureToBuffer(
    src: textureHandle,
    dst: bufferHandle,
    bufferOffset: 0,
    srcOffset: new Offset3D(0, 0, 0),
    extent: new Dimensions(1920, 1080, 1),
    layers: new TextureLayers(0, 1)
);
```

## Recent Changes

- **`StencilState.Reference`**: new. `ReadMask` is now the compare mask; it was used as the reference before.
- **`RenderPass.Stencil`**: its load and store operations and clear value no longer follow those of the depth
  attachment, so a pass can keep the depth and clear the stencil.
- **`RenderTargetFormats`**, **`Format.WithStencil()`**, **`Format.IsStencilFormat()`**: new. The scene depth
  format of one engine, with or without a stencil aspect.
- **`RenderPipelineDesc.DepthClampEnabled`**: new. Clamps the depth instead of clipping at the near and far plane.
- **`IContext.Discard`**: new. Abandons an acquired command buffer when recording fails; without it
  the buffer blocks every other thread that acquires one. Context implementations must add it.
- **Async uploads and dispose**: uploads still queued when the context is disposed complete with
  `ResultCode.InvalidState` instead of never completing.
- **Bounded GPU waits**: `IContext.Wait` and `WaitAll` throw `GpuWaitTimeoutException` when the GPU does
  not finish within `GraphicsSettings.GpuWaitTimeout` (default 10 seconds) instead of blocking forever.
  Raise it for longer submits, or set `Timeout.InfiniteTimeSpan` to restore the old behavior.
  Disposing a context whose GPU hangs, or whose device is lost, throws too and leaks its native resources.
- **Fence-retired ring buffers**: `RingFixSizeBuffer<T>` and `RingElementBuffer<T>` reuse a slot only
  after every submit that may read it has completed, and grow by a slot otherwise. Several renders or
  views per submit no longer overwrite constants the GPU is still reading. `RingSize` can now grow;
  the constructor's ring size is the initial size.
- **`SubmitTimeline`** / **`IContext.SubmitTimeline`**: new. Numbers submits and reports completion
  (`NextSerial`, `CompletedSerial`, `IsCompleted`, `WaitFor`). Context implementations must call
  `OnSubmitted` from `Submit`.
- **`RingElementBuffer<T>.CurrentVersion`**: new, per-slot content version for writers that patch
  only changed elements.

## Architecture Notes

- **Design Patterns**: The package uses an Entity Component System (ECS) for efficient entity management and a Render Graph to manage render node execution order.
- **Dependencies**: HelixToolkit.Nex.Graphics depends on other HelixToolkit.Nex packages for math operations and ECS management.
- **Matrix Conventions**: C# matrices are row-major, while GLSL matrices are column-major, which is important for shader interoperability.
- **Reverse-Z**: The engine uses reverse-Z for projection matrices to improve depth buffer precision.

HelixToolkit.Nex.Graphics is designed to provide a flexible and high-performance graphics framework for C# developers, enabling the creation of sophisticated 3D applications with ease.
