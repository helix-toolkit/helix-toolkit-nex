using HelixToolkit.Nex.glTF.Internal;
using Newtonsoft.Json.Linq;

namespace HelixToolkit.Nex.glTF.Tests.Unit;

/// <summary>
/// The other tests build extension values by hand, so only these cover what the parser returns.
/// </summary>
[TestClass]
public class GltfModelLoaderTests
{
    private static glTFLoader.Schema.Gltf Load(string body)
    {
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.gltf");
        File.WriteAllText(path, $$"""{"asset":{"version":"2.0"},{{body}}}""");
        try
        {
            return GltfModelLoader.Load(path);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public void Load_ReturnsExtensionsAsJTokens()
    {
        const string Extensions =
            """
            "extensions":{"EXT_test":{"value":3},"EXT_null":null}
            """;
        var model = Load(
            $$"""
            {{Extensions}},
            "nodes":[{ {{Extensions}} }],
            "materials":[{ {{Extensions}} }],
            "meshes":[{"primitives":[{"attributes":{"POSITION":0},{{Extensions}} }]}]
            """
        );

        glTFLoader.Schema.GltfProperty[] properties =
        [
            model,
            model.Nodes[0],
            model.Materials[0],
            model.Meshes[0].Primitives[0],
        ];
        foreach (var property in properties)
        {
            var extension = property.Extensions["EXT_test"] as JObject;
            Assert.IsNotNull(extension, $"Wrong value type on {property.GetType().Name}");
            Assert.AreEqual(3, extension.Value<int>("value"));
            Assert.IsNull(property.Extensions["EXT_null"]);
        }
    }

    [TestMethod]
    public void Load_AnimationPointerPath_KeepsTheExtension()
    {
        var model = Load(
            """
            "animations":[{
                "channels":[{"sampler":0,"target":{
                    "path":"pointer",
                    "extensions":{"KHR_animation_pointer":{"pointer":"/nodes/0/scale"}}
                }}],
                "samplers":[{"input":0,"output":1}]
            }]
            """
        );

        var target = model.Animations[0].Channels[0].Target;
        Assert.IsTrue(target.Extensions.ContainsKey("KHR_animation_pointer"));
    }
}
