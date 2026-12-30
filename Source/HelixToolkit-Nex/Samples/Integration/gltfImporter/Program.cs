using HelixToolkit.Nex.Sample.GltfImporter;
using HelixToolkit.Nex.Textures;

// glTF models and the environment map use PNG and JPG images
SkiaSharpCodec.Register();

// Optional argument: a glTF/GLB file to load on startup.
using var app = new GltfImporterApp(args.Length > 0 ? args[0] : null);
app.Run();
