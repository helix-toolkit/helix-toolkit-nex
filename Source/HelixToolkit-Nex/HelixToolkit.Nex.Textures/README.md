# HelixToolkit.Nex.Textures

The `HelixToolkit.Nex.Textures` package is a comprehensive suite for handling texture data within the HelixToolkit-Nex 3D graphics engine. It provides functionality for loading, manipulating, and saving various image formats, as well as creating GPU textures from CPU-side image data. This package is essential for developers working with textures in 3D graphics applications using the HelixToolkit-Nex engine.

## Overview

The `HelixToolkit.Nex.Textures` package is responsible for:
- Loading and saving DDS and TGA images, and other formats (e.g., PNG, JPG, TIFF) with a codec package.
- Managing pixel data with the `Image` class, which acts as a container for texture data.
- Providing utilities for creating GPU textures from images.
- Supporting operations like mipmap generation and texture dimension management.
- Offering a fluent API for combining multiple images into a single texture using the `OmrTextureCombiner`.

This package integrates seamlessly with the HelixToolkit-Nex engine, leveraging its ECS architecture and rendering capabilities to manage textures efficiently.

## Key Types

| Type                 | Description                                                                      |
| -------------------- | -------------------------------------------------------------------------------- |
| `BmpEncoder`         | Sealed BMP encoder (`Instance` singleton). Saves 32-bit RGBA/BGRA. |
| `ChannelComponent`   | Enum identifying a single color channel within a pixel.                          |
| `ChannelSource`      | Abstract class describing the source of a channel value for texture combination. |
| `DDSCodec`           | Internal class for handling DDS image format encoding and decoding.       |
| `IImageDecoder`      | Interface for image decoders, registered with `Image.RegisterDecoder`.           |
| `IImageEncoder`      | Interface for image encoders, registered with `Image.RegisterEncoder`.           |
| `Image`              | Class representing a CPU-side container for pixel data.                          |
| `ImageDescription`   | Struct describing the dimensions, format, and layout of a texture image.         |
| `ImageFileType`      | Identifies a file format by a string ID. Create new values for custom formats.   |
| `OmrTextureCombiner` | Class for combining multiple PBR source images into a single OMR texture.        |
| `PitchCalculator`    | Static utility for computing row pitch, slice pitch, and mipmap level counts.    |
| `TextureCreator`     | Static utility for creating GPU textures from CPU-side image data.               |

## Supported File Formats

| `ImageFileType` | Load | Save | Package                                                      |
| --------------- | ---- | ---- | ------------------------------------------------------------ |
| `Dds`           | Yes  | Yes  | Built in.                                                    |
| `Png`           | Yes  | Yes  | `HelixToolkit.Nex.Textures.SkiaSharp`                        |
| `Jpg`           | Yes  | Yes  | `HelixToolkit.Nex.Textures.SkiaSharp`                        |
| `Webp`          | Yes  | Yes  | `HelixToolkit.Nex.Textures.SkiaSharp`                        |
| `Bmp`           | Yes  | Yes  | Loading: `HelixToolkit.Nex.Textures.SkiaSharp`. Saving RGBA/BGRA images is built in. |
| `Gif`           | Yes  | No   | `HelixToolkit.Nex.Textures.SkiaSharp`                        |
| `Tiff`          | Yes  | Yes  | `HelixToolkit.Nex.Textures.Tiff`                             |
| `Tga`           | Yes  | Yes  | Built in.                                                    |

### Codec Packages

Reference the packages for the formats you use, and register their codecs once at startup:

```csharp
SkiaSharpCodec.Register(); // HelixToolkit.Nex.Textures.SkiaSharp
TiffCodec.Register();      // HelixToolkit.Nex.Textures.Tiff
```

Without the codec, `Image.Load` returns `null` and logs a warning that names the package. If the codec is registered, the warning says that the image is damaged or too large. `Image.LoadOrThrow`, the texture repository and the glTF importer report it in their error message.

**Upgrading**: earlier versions contained these codecs. If your app loads anything other than DDS and TGA images, including glTF models with PNG or JPG textures, add the packages and calls above. `SkiaSharpDecoder` and `TiffDecoder` are now `SkiaSharpCodec` and `TiffCodec`.

## Usage Examples

### Loading and Saving Images

```csharp
// Load an image from a file
Image? image = Image.Load("texture.png");

// Save the image to a different format
if (image != null)
{
    image.Save("texture.dds", ImageFileType.Dds);
}
```

### Loading or Throwing

`Image.LoadOrThrow` loads an image from a file or stream, and throws an `InvalidOperationException` instead of returning `null`. The message names the codec package if the format needs one.

```csharp
try
{
    using Image image = Image.LoadOrThrow("texture.png");
    // Use the image here
}
catch (InvalidOperationException ex)
{
    // For example: no SkiaSharp codec is registered for PNG files
    Console.WriteLine(ex.Message);
}
```

### Loading from Unmanaged Memory

`Image.Load(IntPtr, int, bool)` never frees the buffer it is given. The caller keeps ownership in all cases, including when loading returns `null` or throws. With `makeACopy: false` (the default), the image may use the buffer directly, so keep it valid until the image is disposed.

```csharp
IntPtr buffer = Marshal.AllocHGlobal(size);
try
{
    // Fill the buffer with the contents of an image file, then load it
    using Image? image = Image.Load(buffer, size, makeACopy: false);
    // Use the image here
}
finally
{
    // The image is already disposed
    Marshal.FreeHGlobal(buffer);
}
```

### Adding Custom Formats

Implement `IImageDecoder` to load a format and `IImageEncoder` to save it, then register them once at startup. Both can be the same class.

```csharp
public sealed class QoiCodec : IImageDecoder, IImageEncoder
{
    public static readonly ImageFileType FileType = new("Qoi");

    public IReadOnlyList<ImageFileType> FileTypes { get; } = [FileType];

    public unsafe Image? Decode(IntPtr dataPointer, int dataSize, bool makeACopy)
    {
        var data = new ReadOnlySpan<byte>((void*)dataPointer, dataSize);
        if (!data.StartsWith("qoif"u8))
        {
            return null; // Not this format: the next decoder is tried
        }

        // Read the size, check it with Image.IsDecodableSize(width, height, bytesPerPixel), then create and fill the image
    }

    public void Save(PixelBuffer[] pixelBuffers, int count, ImageDescription description, Stream stream, ImageFileType fileType)
    {
        // Write the image to the stream
    }
}

var codec = new QoiCodec();
Image.RegisterDecoder(codec);
Image.RegisterEncoder(codec);

using Image? image = Image.Load("texture.qoi");
image?.Save("copy.qoi", QoiCodec.FileType);
```

- `Image.Load` detects the format from the data, not from the file name. The decoder registered last is tried first, so custom decoders can also replace the built-in ones.
- A decoder should check the signature of the data and return `null` if it does not match. An exception ends loading without trying other decoders.
- The encoder registered last for a file type is used.
- `Image.UnregisterDecoder` and `Image.UnregisterEncoder` remove a codec. The ones registered before it are used again.
- Registration is thread-safe. Codecs must be thread-safe too, because images can be loaded on several threads.

### Accessing Pixel Rows

`PixelBuffer.GetRowSpan` returns a span over one row of pixels, which avoids manual pointer arithmetic. The row span covers `Width * PixelSize` bytes starting at the row's start, so padding bytes between rows (`RowStride`) are excluded.

```csharp
Image? image = Image.Load("texture.png");
if (image != null)
{
    using (image)
    {
        PixelBuffer pb = image.GetPixelBuffer(0, 0);

        // Byte view of the first row
        Span<byte> bytes = pb.GetRowSpan(0);

        // Typed view of the same row (T must be unmanaged)
        Span<uint> pixels = pb.GetRowSpan<uint>(0);
    }
}
```

### Creating a GPU Texture

```csharp
// Assume 'context' is a valid IContext instance
Image? image = Image.Load("texture.png");
if (image != null)
{
    using (image)
    {
        TextureResource texture = TextureCreator.CreateTexture(context, image, generateMipmaps: true, "MyTexture");
    }
}
```

`generateMipmaps` applies to images with a single mip level. It has no effect on block-compressed images, because the GPU cannot generate their mipmaps; store the mip levels in the file instead.

### Creating a GPU Texture Asynchronously

```csharp
// Assume 'context' is a valid IContext instance
Image? image = Image.Load("texture.png");
if (image != null)
{
    using (image)
    {
        var (result, texture, uploadHandle) = TextureCreator.CreateTextureAsyncWithResource(context, image, generateMipmaps: true, "MyTexture");
        if (result == ResultCode.Ok)
        {
            // Use texture and await uploadHandle if needed
        }
    }
}
```

### Failed Uploads

- `CreateTexture` throws `InvalidOperationException` when the texture cannot be created or uploaded, in Debug and Release builds.
- `CreateTextureAsync` throws when the texture cannot be created. When the upload fails, it disposes the texture, and the upload handle completes with the error and an empty texture handle.
- `CreateTextureAsyncWithResource` returns the error when the texture cannot be created. When the upload fails, the upload handle completes with the error, and the caller still owns the returned texture and disposes it.

### Cubemaps and Face Ordering

Cubemaps (`TextureDimension.TextureCube`, `ArraySize = 6`) store their six faces as array slices `0..5`. Both the DDS codec and `Image.NewCube(faces)` use — and require — the standard **D3D/Vulkan cube face order**, which is preserved verbatim through the whole pipeline (no reordering or flipping happens on load, save, or GPU upload):

| Slice | Face  | Skybox name |
| ----- | ----- | ----------- |
| 0     | `+X`  | right       |
| 1     | `-X`  | left        |
| 2     | `+Y`  | top         |
| 3     | `-Y`  | bottom      |
| 4     | `+Z`  | front       |
| 5     | `-Z`  | back        |

**A cubemap `.dds` must store its faces in this order.** DDS files authored by standard tooling (e.g. `texassemble`, `texconv`, NVIDIA Texture Tools) already follow it, so a correctly authored cube DDS loads with no remapping. If a cubemap looks scrambled, the faces are in the wrong slots (a face-ordering problem); if it looks merely mirrored, upside-down, or front/back-swapped, that is an orientation (handedness) issue that must be corrected in the source cubemap.

```csharp
// Assemble a cube Image from six square, equally sized faces in +X,-X,+Y,-Y,+Z,-Z order.
Image[] faces =
[
    Image.Load("right.png")!,  // +X
    Image.Load("left.png")!,   // -X
    Image.Load("top.png")!,    // +Y
    Image.Load("bottom.png")!, // -Y
    Image.Load("front.png")!,  // +Z
    Image.Load("back.png")!,   // -Z
];
using Image cube = Image.NewCube(faces);
cube.Save("skybox.dds", ImageFileType.Dds); // written back in the same face order
```

### Combining Textures

```csharp
var combiner = new OmrTextureCombiner()
    .WithOcclusion("occlusion.png", ChannelComponent.R)
    .WithMetallic("metallic.png", ChannelComponent.G)
    .WithRoughnessFromGloss("gloss.png", ChannelComponent.B);

Image combinedImage = combiner.Combine();
combinedImage.Save("combined_omr.png", ImageFileType.Png);
```

## Architecture Notes

- **Design Patterns**: The package uses a fluent builder pattern for the `OmrTextureCombiner` to facilitate easy configuration of texture channels.
- **Dependencies**: It relies on the `HelixToolkit.Nex.Graphics` package for GPU texture creation and management.
- **Integration**: The package is designed to work within the HelixToolkit-Nex engine's ECS architecture, allowing for efficient texture management and rendering.
- **Performance**: Utilizes GPU-based operations for efficient texture processing, including mipmap generation and texture uploads.
- **Untrusted files**: Image sizes are checked before pixels are allocated. DDS headers must match the size of the file (`InvalidOperationException` otherwise). The other decoders return `null` for images whose decoded size exceeds `Image.MaxDecodedSizeInBytes` (1 GiB by default).

## Build Configurations

The project now supports additional build configurations for Linux:
- `LinuxDebug`
- `LinuxRelease`

These configurations allow for building and testing the package on Linux environments, expanding the versatility and deployment options for developers using the HelixToolkit-Nex engine.

## Target Framework

The package now targets `.NET 10.0`, ensuring compatibility with the latest features and improvements in the .NET ecosystem.

```
