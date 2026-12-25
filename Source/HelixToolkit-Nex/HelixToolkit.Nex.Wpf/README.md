# HelixToolkit.Nex.Wpf

HelixToolkit.Nex.Wpf is a package designed to integrate the HelixToolkit.Nex 3D graphics engine with Windows Presentation Foundation (WPF) applications. It provides a seamless way to render 3D content within WPF applications using the Vulkan API, leveraging Direct3D9 for interop with WPF's D3DImage.

## Overview

HelixToolkit.Nex.Wpf bridges the gap between the HelixToolkit.Nex engine and WPF, allowing developers to embed high-performance 3D graphics into their WPF applications. The package utilizes Direct3D9 for creating shared textures that can be used as back buffers in WPF, and Vulkan for rendering. This setup enables efficient rendering and resource sharing between the graphics engine and the WPF UI.

Key concepts include:
- **D3D9 and Vulkan Interop**: Uses Direct3D9 to create shared textures for WPF's D3DImage, which are then imported into Vulkan for rendering.
- **Adapter selection**: The D3D9Ex device always uses adapter 0 (the display adapter). `HelixViewport` creates its D3D11 device on the same LUID and validates that the externally owned engine's Vulkan device also matches. Create the engine with `RequiredDeviceLuid = D3D9AdapterInfo.GetAdapterLuid()`.
- **KMT / NT-handle fallback**: On adapters that support KMT imports (for example NVIDIA), the D3D9 shared texture is imported directly with zero copies. On adapters that do not (for example Intel integrated GPUs), the viewport renders into an NT-handle texture and copies it into the D3D9 back buffer each frame.
- **Viewport Management**: Provides a `HelixViewport` control for hosting 3D content, supporting multiple viewports sharing a single engine instance.
- **Dependency Properties**: Simplifies the creation and management of dependency properties within WPF.

## Key Types

| Type                     | Description                                                                 |
|--------------------------|-----------------------------------------------------------------------------|
| `D3D9DeviceManager`      | Manages the D3D9 context and device for WPF D3DImage interop.               |
| `HelixProperty`          | Provides static methods to register dependency properties and attached properties. |
| `HelixViewport`          | A WPF control that hosts the HelixToolkit.Nex 3D engine output.             |

## Usage Examples

### Creating a HelixViewport

```csharp
var viewport = new HelixViewport();
// Handle viewport events and rendering logic
```

### Creating an engine for the viewport

```csharp
using var d3d11 = new D3D11DeviceManager(D3D9AdapterInfo.GetAdapterLuid());
using var context = VulkanBuilder.CreateHeadless(new VulkanContextConfig
{
    EnableExternalMemoryWin32 = true,
    RequiredDeviceLuid = d3d11.AdapterLuid,
});
var engine = EngineBuilder.Create(context)
    .WithDefaultNodes()
    .WithInteropTarget(EngineInteropTarget.WPF)
    .Build();
```

The viewport throws `InvalidOperationException` when the engine's Vulkan LUID does not match the D3D9 adapter, because the shared texture cannot be opened across adapters.

### NT-handle fallback synchronization

On adapters without KMT import support, the viewport renders into an NT-handle texture and copies it into the D3D9 back buffer. The viewport calls `Engine.WaitForIdle()` before the copy, so every Vulkan submission that writes the source texture has completed. The D3D11 device then acquires key 0 of the texture's keyed mutex, calls `CopyResource`, and releases key 0. The keyed mutex is required because Intel rejects `SharedNTHandle` without `SharedKeyedMutex`. The viewport does not submit a Vulkan keyed-mutex acquire/release for this texture; it relies on `WaitForIdle` so Vulkan and the D3D11 copy never access the texture concurrently. The copy is asynchronous, so the viewport also waits on a D3D11 event query before presenting or reusing the source texture.

### Viewport Lifetime

`Unloaded` only suspends rendering so the same `HelixViewport` can be loaded
again. The owner must call `Dispose()` when the viewport instance will no
longer be used. Dispose every viewport before disposing its externally owned
`Engine`.

### Registering a Dependency Property

```csharp
public static readonly DependencyProperty MyProperty = HelixProperty.Register<MyControl, int>(
    "MyProperty",
    0,
    isTwoWayBinding: true
);
```

### Managing D3D9 Device

`D3D9DeviceManager.AdapterLuid` returns the 8-byte LUID of the adapter used by the D3D9Ex device. Pass this value to the `D3D11DeviceManager` constructor so the D3D11 device opens the shared texture on the same adapter.

```csharp
using (var deviceManager = new D3D9DeviceManager())
{
    var context = deviceManager.Context;
    var device = deviceManager.Device;
    byte[] adapterLuid = deviceManager.AdapterLuid;
    // Use context and device for rendering operations
}
```

## GPU Hang and Device Loss

When the GPU hangs (see `GraphicsSettings.GpuWaitTimeout`) or the device is lost, the viewport stops rendering, sets `IsEngineFaulted` and raises `EngineFaulted`. Assign a new `Engine` to resume; the viewport then also recreates its D3D9 and D3D11 devices.

Disposing the old engine's context waits for the GPU once more. If it still hangs or the device is lost, `Dispose` throws after up to `GpuWaitTimeout` and the context's native resources are leaked. Catch the exception.

## Architecture Notes

- **Design Patterns**: The package employs the Factory pattern for creating shared textures and importing them into Vulkan. It also uses the Observer pattern for event handling in the `HelixViewport`.
- **Dependencies**: Relies on the Vortice.Direct3D9 library for Direct3D9 operations and the HelixToolkit.Nex engine for Vulkan rendering.
- **Interop Strategy**: Utilizes `VK_KHR_external_memory_win32` for sharing textures between Direct3D9 and Vulkan. The KMT path is zero-copy; the NT-handle fallback uses a per-frame `CopyResource` after `Engine.WaitForIdle()`.
- **GPU switching**: After a MUX switch, D3D9 adapter 0 becomes the discrete GPU, so the same code uses the KMT path without configuration changes.
