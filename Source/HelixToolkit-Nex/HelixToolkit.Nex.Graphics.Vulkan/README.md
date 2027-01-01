# HelixToolkit.Nex.Graphics.Vulkan

HelixToolkit.Nex.Graphics.Vulkan is a C# package that provides a robust and efficient interface for 3D graphics rendering using the Vulkan API. It is part of the HelixToolkit-Nex engine, designed to leverage Vulkan's capabilities for high-performance graphics applications.

## Overview

HelixToolkit.Nex.Graphics.Vulkan is a critical component of the HelixToolkit-Nex engine, responsible for managing Vulkan-based rendering operations. It provides abstractions for command buffers, pipelines, and other Vulkan constructs, facilitating the creation and management of complex 3D scenes. The package integrates with the engine's ECS architecture and render graph system, ensuring efficient rendering and resource management.

Key features include:
- Reverse-Z projection matrices for improved depth precision.
- Forward Plus light culling for efficient lighting calculations.
- GPU-based frustum and instance culling for optimized rendering.
- Support for Vulkan's advanced features like mesh shaders and dynamic rendering.
- Enhanced support for Vulkan features such as `shaderSampledImageArrayDynamicIndexing`, `shaderInt64`, `shaderInt16`, `extendedDynamicState`, and `colorWriteEnable`.
- Support for Linux configurations with `LinuxDebug` and `LinuxRelease`.
- New support for Linux external-memory-fd extensions for interop with Avalonia/EGL.

## Key Types

| Type                          | Description                                                                 |
|-------------------------------|-----------------------------------------------------------------------------|
| `CommandBuffer`               | Manages Vulkan command buffers for recording GPU commands.                  |
| `VulkanContext`               | Represents the Vulkan graphics context, managing device and resource setup. |
| `VulkanImage`                 | Encapsulates Vulkan image resources, including views and memory management. |
| `VulkanImmediateCommands`     | Handles immediate command buffer execution and synchronization.             |
| `VulkanPipelineBuilder`       | Facilitates the creation of Vulkan graphics pipelines.                      |
| `VulkanStagingDevice`         | Manages staging buffers for efficient data transfer to the GPU.             |
| `VulkanContextInterop`        | Public helpers for interop layers; exposes the selected physical-device LUID. |
| `BarrierPlanner`              | Provides GPU-free helpers for deciding what barriers to emit.               |
| `SpirvDiskCache` (internal)   | Keeps compiled shaders on disk. Enabled by `VulkanContextConfig.ShaderCacheDirectory`. |
| `Bindings` (enum)             | Defines descriptor set binding points for Vulkan pipelines.                 |
| `DeviceQueues`                | Manages Vulkan device queues for graphics, compute, and transfer operations.|

## Usage Examples

### Creating a Vulkan Context

```csharp
var config = new VulkanContextConfig
{
    EnableValidation = true,
    EnableVma = true,
    TerminateOnValidationError = false,
    PreferredPresentMode = VkPresentModeKHR.FifoRelaxed,
    ForceIntegratedGPU = false, // ignored when RequiredDeviceLuid is set
    RequiredDeviceLuid = null,  // set to a DXGI/D3D9 adapter LUID for interop
    MaxStagingBufferSize = 128u * 1024u * 1024u,
    EnableExternalMemoryFd = true // Enable external memory FD for Linux interop
};

var context = VulkanBuilder.Create(config, windowHandle, displayHandle);
```

### Caching compiled shaders

Compiling the GLSL shaders takes most of the startup time. Set `ShaderCacheDirectory` to keep the compiled SPIR-V on disk:

```csharp
var config = new VulkanContextConfig
{
    ShaderCacheDirectory = Path.Combine(
        // Without Create, the path is empty on Linux if the folder does not exist
        Environment.GetFolderPath(
            Environment.SpecialFolder.LocalApplicationData,
            Environment.SpecialFolderOption.Create
        ),
        "MyApplication",
        "ShaderCache"
    ),
};
```

- The cache is disabled by default.
- A shader is compiled again when its source, one of its includes or defines, the compiler, the GPU or the driver changes.
- Damaged files are ignored and replaced. The directory can be deleted at any time.
- The least recently used shaders are deleted when the directory exceeds about 64 MB. Applications that share it only notice the shaders of each other when they start or clean up.
- The files are passed to the driver, so use a directory that only the user can write to.

### Selecting an adapter for external-memory interop

When sharing textures with D3D11 (WPF, WinUI, or Avalonia on Windows), select the physical device whose LUID matches the DXGI adapter:

```csharp
byte[] adapterLuid = D3D9AdapterInfo.GetAdapterLuid();
var config = new VulkanContextConfig
{
    EnableExternalMemoryWin32 = true,
    RequiredDeviceLuid = adapterLuid,
};
```

When `EnableExternalMemoryWin32` is true and the driver supports it, `VK_KHR_win32_keyed_mutex` is enabled as well for D3D11 keyed-mutex synchronization.

`RequiredDeviceLuid` takes precedence over `ForceIntegratedGPU`. Use `VulkanContextInterop.GetPhysicalDeviceLuid(context)` to read the selected device's LUID when building the matching D3D11 device. When the required LUID is not found, context creation fails with an error listing the available device LUIDs.

### Recording Commands

```csharp
var commandBuffer = context.AcquireCommandBuffer();
commandBuffer.BeginEncoding();
commandBuffer.BeginRendering(renderPass, framebuffer, dependencies);
commandBuffer.BindRenderPipeline(pipelineHandle);
commandBuffer.Draw(vertexCount, instanceCount, firstVertex, baseInstance);
commandBuffer.EndRendering();
commandBuffer.EndEncoding();
context.Submit(commandBuffer, presentTexture, syncInfo);
```

`Submit` with a `KeyedMutexSyncType.D3D11SharedFence` sync type throws `NotSupportedException` when `VK_KHR_win32_keyed_mutex` is not enabled on the Vulkan device. Create the context with `EnableExternalMemoryWin32 = true` on a driver that supports this extension.

`Submit` with a `KeyedMutexSyncType.ExternalSemaphore` sync type serializes the engine's writes against the external consumer using binary semaphores instead of a keyed mutex. Set `WaitSemaphoreHandle` to make the engine wait on the consumer's read-finished semaphore before writing the shared image, and set `SignalSemaphoreHandle` to signal the render-finished semaphore the consumer waits on. The signal value is ignored because the semaphores are binary. A handle value of zero skips the corresponding wait or signal.

If `Submit` throws, the command buffer is discarded before the exception propagates, so the caller does not need to call `Discard` afterward.

### Checking Win32 Keyed-Mutex Support

Use `VulkanContextInterop.HasWin32KeyedMutex` to check whether `VK_KHR_win32_keyed_mutex` is enabled on the context's Vulkan device before submitting a `D3D11SharedFence` sync:

```csharp
if (VulkanContextInterop.HasWin32KeyedMutex(context))
{
    context.Submit(commandBuffer, presentTexture, syncInfo);
}
else
{
    Console.WriteLine("VK_KHR_win32_keyed_mutex is not enabled on this device.");
}
```

The check reflects the extension actually enabled on the device, including extensions forced through `VulkanContextConfig.ExtensionsDevice`, not only driver support.

### Discarding a Command Buffer

Use `Discard` to release a primary command buffer acquired with `AcquireCommandBuffer` without submitting it. Passing a secondary command buffer throws `ArgumentException`. Discarding a command buffer that is not recorded by the current thread has no effect.

```csharp
var commandBuffer = context.AcquireCommandBuffer();
commandBuffer.BeginEncoding();
// Decide not to submit the recorded work.
context.Discard(commandBuffer);
```

### Creating a Texture

```csharp
var textureDesc = new TextureDesc
{
    Format = Format.RGBA_UN8,
    Dimensions = new Dimensions(1024, 1024, 1),
    Usage = TextureUsageBits.Sampled | TextureUsageBits.Storage
};

context.CreateTexture(textureDesc, out var textureResource, "MyTexture");
```

### Generating Mipmaps

```csharp
context.GenerateMipmap(textureResource.Handle, out uint levels);
Console.WriteLine($"Generated {levels} mipmap levels.");
```

### Enabling Color Write

```csharp
var colorWrites = new bool[] { true, false, true }; // Enable/disable color writes for attachments
commandBuffer.SetColorWriteEnabled(colorWrites);
```

### Setting Color Write for Specific Attachments

```csharp
commandBuffer.SetColorWriteEnabled(true, false, true, false);
```

### Copying Texture to Buffer

```csharp
commandBuffer.CopyTextureToBuffer(
    srcTextureHandle,
    dstBufferHandle,
    bufferOffset: 0,
    srcOffset: new Offset3D(0, 0, 0),
    extent: new Dimensions(512, 512, 1),
    layers: new TextureLayers(0, 1, 0, 1)
);
```

### Setting Cull Mode

```csharp
commandBuffer.SetCullMode(CullMode.Back);
```

### Enabling Depth Clamp in a Pipeline Builder

`VulkanPipelineBuilder.DepthClamp(bool enable)` sets `depthClampEnable` on the rasterization state of the pipeline being built. With depth clamping enabled, fragments outside the near and far planes are clamped to the depth range instead of being clipped. The builder methods return the builder, so calls can be chained.

```csharp
// builder is the VulkanPipelineBuilder that is configuring a graphics pipeline
builder.DepthClamp(true);
```

### Marking a Buffer as Dirty

```csharp
context.MarkDirty(bufferHandle);
```

### Marking a Buffer for Host Write

```csharp
context.MarkHostWrite(bufferHandle, offset: 0, size: 1024);
```

### Using Image Barriers

```csharp
var transition = ImageTransition.ToShaderReadOnly;
if (commandBuffer.ImageBarrier(textureHandle, transition))
{
    Console.WriteLine("Image barrier applied successfully.");
}
```

### Using Buffer Barriers

```csharp
commandBuffer.Barrier(bufferHandle, PipelineStageFlags.FragmentShader, AccessFlags.ShaderRead);
```

### Transitioning Textures to Shader Read-Only

```csharp
commandBuffer.TransitionToShaderReadOnly(textureHandle, ShaderStage.Vertex);
```

### Multiview Rendering into Array or Cube Layers

Set `RenderPass.ViewMask` to broadcast each draw to the selected layers of a layered attachment
(e.g. `0b111111` for all six faces of a cube); the shader reads the target layer from
`gl_ViewIndex` (`#extension GL_EXT_multiview : require`). The attachment is bound as a 2D-array
view over all of the image's layers, so leave `AttachmentDesc.Layer` at 0.

```csharp
pass.ViewMask = 0b11_1111;
pass.Colors[0].Layer = 0;
framebuffer.Colors[0].Texture = cubeTexture;
commandBuffer.BeginRendering(pass, framebuffer, deps);
commandBuffer.Draw(3); // drawn once per face
commandBuffer.EndRendering();
```

## Architecture Notes

Swapchain:
- `GetCurrentSwapchainTexture()` recreates a swapchain that is out of date, for example after a window was resized, or minimized and restored. Pipelines and other resources stay valid. Still call `RecreateSwapchain()` when the window is resized, since some drivers keep the old size usable.
- `RecreateSwapchain()` is postponed while the window is minimized. If creating a swapchain fails, the next `GetCurrentSwapchainTexture()` tries again.
- It returns `TextureHandle.Null` while the window is minimized. Skip the frame, or submit commands that were already recorded with `TextureHandle.Null` instead of presenting them.

Transfers through `VulkanStagingDevice`:
- The staging buffer is at most 128 MiB. Larger buffer transfers and texture uploads are split automatically, except multi-planar (YUV) texture uploads, which return `ResultCode.OutOfMemory` when they exceed the staging limit. A single texture download is limited to that size, so read larger textures in regions; otherwise `ResultCode.OutOfMemory` is returned.
- Texture uploads and downloads return `ResultCode.ArgumentOutOfRange` when the data size is smaller than the requested range. Texture uploads also return `ResultCode.ArgumentOutOfRange` when the requested mip levels or layers exceed the texture's.
- 3D textures are uploaded as a whole: uploading a part of one returns `ResultCode.NotSupported`. A 3D upload can cover several consecutive mip levels starting at `TextureRangeDesc.MipLevel`, with each level's slices tightly packed and followed by the next level.

Asynchronous uploads on GPUs with a dedicated transfer queue:
- Buffer uploads use a separate staging buffer. It is created by the first upload, grows with larger ones to at most 64 MiB and is kept until the context is disposed. Larger uploads are split automatically.
- Texture uploads run on the same background thread but go through `VulkanStagingDevice`.
- Buffers are shared between the graphics and the transfer queue family (`VK_SHARING_MODE_CONCURRENT`). Submits to the graphics queue wait for a semaphore of the completed uploads, so commands that are submitted after an upload has completed see its data.

Cube textures:
- `TextureDesc.NumLayers` is the number of cubes, while `TextureViewDesc.Layer` and `NumLayers` count faces: use 6 layers for a view of a single cube.
- Arrays of cubemaps need the `imageCubeArray` device feature. On other GPUs, creating them or a view of several cubes returns `ResultCode.NotSupported`.

Dependencies:
- HelixToolkit.Nex.Maths
- HelixToolkit.Nex.Shaders
- Vortice.Vulkan
- Microsoft.Extensions.Logging

## Compatibility

- The device must support `shaderClipDistance`, which the cross sections use. Creating the context throws otherwise.
- Updated to target .NET 10.0 for improved performance and feature support.
