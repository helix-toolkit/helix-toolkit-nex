using System.Text.Json;
using glTFLoader;
using glTFLoader.Schema;
using Newtonsoft.Json.Linq;

namespace HelixToolkit.Nex.glTF.Internal;

/// <summary>
/// Parses glTF/GLB files with <see cref="Interface"/> and prepares the extensions for the converters.
/// </summary>
internal static class GltfModelLoader
{
    /// <summary>
    /// Loads the model. <see cref="Interface"/> returns extension values as <see cref="JsonElement"/>,
    /// but the converters expect <see cref="JToken"/> and treat anything else as malformed.
    /// </summary>
    /// <exception cref="InvalidDataException">The file is a malformed or truncated GLB file.</exception>
    public static Gltf Load(string filePath)
    {
        // The library allocates the JSON chunk using its declared length, so validate that first.
        using (var stream = File.OpenRead(filePath))
        {
            if (GlbContainer.HasMagic(stream))
            {
                GlbContainer.Validate(stream);
            }
        }

        var model = Interface.LoadModel(filePath);

        ConvertExtensions(model);
        foreach (var node in model.Nodes ?? [])
        {
            ConvertExtensions(node);
        }
        foreach (var material in model.Materials ?? [])
        {
            ConvertExtensions(material);
        }
        foreach (var mesh in model.Meshes ?? [])
        {
            foreach (var primitive in mesh.Primitives ?? [])
            {
                ConvertExtensions(primitive);
            }
        }
        return model;
    }

    private static void ConvertExtensions(GltfProperty property)
    {
        if (property.Extensions is not { } extensions)
        {
            return;
        }
        foreach (var name in extensions.Keys.ToArray())
        {
            if (extensions[name] is JsonElement element)
            {
                extensions[name] = JToken.Parse(element.GetRawText());
            }
        }
    }
}
