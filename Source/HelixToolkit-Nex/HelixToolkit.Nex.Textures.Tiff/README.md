# HelixToolkit.Nex.Textures.Tiff

Loads and saves TIFF images for [HelixToolkit.Nex.Textures](https://www.nuget.org/packages/HelixToolkit.Nex.Textures).

## Usage

Reference this package and register the codec once at startup, before the first image is loaded:

```csharp
using HelixToolkit.Nex.Textures;

TiffCodec.Register();
```

`Image.Load`, `Image.Save`, the texture repository and the glTF importer then support these formats. Registration is explicit, so that it also works in trimmed and AOT-compiled apps. Referencing the package alone does not enable the codec.

## Supported File Formats

| `ImageFileType` | Load | Save |
| --------------- | ---- | ---- |
| `Tiff`          | Yes  | Yes  |


## Notes

- Images are decoded to `Format.RGBA_UN8`.
- Images larger than `Image.MaxDecodedSizeInBytes` are rejected before their pixels are allocated.
- Saving supports uncompressed pixel formats with 8 or 16 bits per channel. Two-channel formats are expanded to RGB.

## Dependencies

- `HelixToolkit.Nex.Textures`
- `BitMiracle.LibTiff.NET`
