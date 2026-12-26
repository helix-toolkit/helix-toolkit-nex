# HelixToolkit.Nex.Interop.DirectX

The `HelixToolkit.Nex.Interop.DirectX` package provides interoperability between DirectX and Vulkan within the HelixToolkit-Nex 3D graphics engine. It facilitates the sharing of textures and resources between DirectX and Vulkan, enabling seamless integration and rendering across different graphics APIs.

## Overview

This package is designed to bridge the gap between DirectX and Vulkan by managing shared resources and device contexts. It plays a crucial role in scenarios where applications need to leverage both DirectX and Vulkan capabilities, such as in mixed rendering pipelines or when transitioning from DirectX to Vulkan. The package includes classes and interfaces for managing DirectX devices, creating shared textures, and importing these textures into Vulkan.

## Key Types

| Type Name                | Description                                                                 |
|--------------------------|-----------------------------------------------------------------------------|
| `D3D11DeviceManager`     | Manages the D3D11 device. By default selects the adapter with the most dedicated video memory; can be pinned to an 8-byte LUID to target an integrated or discrete GPU. Use `IsDeviceRemoved` to detect when the device has been removed (for example after a GPU reset or driver update). |
| `D3D9AdapterInfo`        | Queries the 8-byte LUID of the D3D9Ex adapter used by WPF's `D3DImage`.     |
| `KeyedMutexInterop`      | Raw `IDXGIKeyedMutex` acquire/release calls that return the HRESULT unchanged, so `WAIT_TIMEOUT` and `WAIT_ABANDONED` can be distinguished from success. |
| `LuidUtils`              | Converts and compares DXGI/D3D9 LUIDs in the 8-byte format used by Vulkan. |
| `SharedHandleType`       | Enum identifying the type of shared handle used for DirectX-Vulkan interop. |
| `SharedTextureFactory`   | Static class for creating D3D11 textures in shared mode for Vulkan interop. |
| `SharedTextureResult`    | Result of creating a shared D3D11 texture for Vulkan interop.               |

## Usage Examples

### Creating a Shared Texture for WPF

WPF's `D3DImage` back buffer is a D3D9Ex texture. The D3D11 device and the Vulkan engine must use the same adapter as that D3D9Ex device:

```csharp
var d3d11Manager = new D3D11DeviceManager(D3D9AdapterInfo.GetAdapterLuid());
nint d3d9SharedHandle = /* obtain from D3D9 */;
var sharedTexture = SharedTextureFactory.CreateForWpf(d3d11Manager, d3d9SharedHandle);
```

The WPF path prefers a KMT handle. When the Vulkan driver cannot import KMT for the format (for example Intel integrated GPUs), create an NT-handle texture and copy it into the D3D9-opened texture:

```csharp
var copyTarget = SharedTextureFactory.OpenSharedTexture(d3d11Manager, d3d9SharedHandle);
var renderTarget = SharedTextureFactory.CreateSharedNtTexture(
    d3d11Manager,
    width,
    height,
    Vortice.DXGI.Format.B8G8R8A8_UNorm
);
```

### Creating a Shared Texture for WinUI

```csharp
var d3d11Manager = new D3D11DeviceManager();
uint width = 1920;
uint height = 1080;
var sharedTexture = SharedTextureFactory.CreateForWinUI(d3d11Manager, width, height);
```

### Synchronizing a Shared Texture with a Keyed Mutex

`KeyedMutexInterop` wraps the `IDXGIKeyedMutex` acquire and release calls and returns the raw HRESULT. Use it when you need to distinguish `WAIT_TIMEOUT` and `WAIT_ABANDONED` from success:

```csharp
using Vortice.DXGI;

using var mutex = sharedTexture.Texture.QueryInterface<IDXGIKeyedMutex>();

int hr = KeyedMutexInterop.AcquireSync(mutex, key: 0, milliseconds: 1000);
if (hr == KeyedMutexInterop.WaitTimeoutHResult)
{
    // Not released by the other owner in time; skip this frame.
    return;
}
KeyedMutexInterop.ThrowIfNotOk(hr); // Throws on failure or WAIT_ABANDONED

// ... use the texture ...

KeyedMutexInterop.ReleaseSync(mutex, key: 0);
```

## Architecture Notes

- **Design Patterns**: The package utilizes the Factory pattern for creating shared textures (`SharedTextureFactory`) and the Adapter pattern for managing device contexts (`D3D11DeviceManager`).
- **Dependencies**: This package depends on other HelixToolkit.Nex packages, specifically those related to Vulkan graphics (`HelixToolkit.Nex.Graphics.Vulkan`) and rendering contexts.
- **Interop Strategy**: The package employs `VK_KHR_external_memory_win32` for Vulkan-DirectX interop, allowing textures to be shared across APIs efficiently.
- **Keyed mutex**: NT-handle textures are always created with `SharedNTHandle | SharedKeyedMutex`. Some drivers (notably Intel) reject an NT-handle texture without the keyed-mutex flag with `E_INVALIDARG`, even when synchronization uses explicit GPU waits.
- **Platform Support**: The project targets `net10.0`, allowing it to restore and build on any OS. However, DirectX interop is only applicable on Windows, as the Vortice DirectX bindings resolve P/Invokes into d3d11/dxgi at runtime on Windows. Usage should be guarded with `OperatingSystem.IsWindows()`.
