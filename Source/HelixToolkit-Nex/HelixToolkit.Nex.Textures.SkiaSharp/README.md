# HelixToolkit.Nex.Textures.SkiaSharp

Loads and saves PNG, JPG and WebP images, and loads BMP and GIF images, for [HelixToolkit.Nex.Textures](https://www.nuget.org/packages/HelixToolkit.Nex.Textures). Most glTF models need it, because their textures are PNG or JPG images.

## Usage

Reference this package and register the codec once at startup, before the first image is loaded:

```csharp
using HelixToolkit.Nex.Textures;

SkiaSharpCodec.Register();
```

`Image.Load`, `Image.Save`, the texture repository and the glTF importer then support these formats. Registration is explicit, so that it also works in trimmed and AOT-compiled apps. Referencing the package alone does not enable the codec.

## Supported File Formats

| `ImageFileType` | Load | Save |
| --------------- | ---- | ---- |
| `Png`           | Yes  | Yes  |
| `Jpg`           | Yes  | Yes  |
| `Webp`          | Yes  | Yes  |
| `Bmp`           | Yes  | No (`HelixToolkit.Nex.Textures` saves BMP itself) |
| `Gif`           | Yes  | No   |


## Notes

- Images are decoded to `Format.RGBA_UN8`.
- Images larger than `Image.MaxDecodedSizeInBytes` are rejected before their pixels are allocated.
- Saving throws an `InvalidOperationException` if SkiaSharp cannot encode the image, for example because it is too large for the file type.

## Dependencies

- `HelixToolkit.Nex.Textures`
- `SkiaSharp`, including its native libraries
