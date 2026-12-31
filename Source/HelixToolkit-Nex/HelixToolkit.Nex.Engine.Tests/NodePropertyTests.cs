using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using HelixToolkit.Nex.ECS;
using HelixToolkit.Nex.Lights;
using HelixToolkit.Nex.Maths;
using HelixToolkit.Nex.Scene;

namespace HelixToolkit.Nex.Engine.Tests;

/// <summary>
/// The nodes expose the fields of their component as properties. Each must change its own field only.
/// </summary>
[TestClass]
public class NodePropertyTests
{
    // These add and remove tags and exclude each other
    private static readonly string[] _excluded =
    [
        nameof(MeshNode.IsTransparent),
        nameof(MeshNode.IsAlphaMask),
    ];

    [TestMethod]
    [DataRow(typeof(MeshNode), 8)]
    [DataRow(typeof(LineNode), 12)]
    [DataRow(typeof(PointCloudNode), 10)]
    [DataRow(typeof(DirectionalLightNode), 3)]
    [DataRow(typeof(SpotLightNode), 6)]
    public void Setter_ChangesOnlyItsProperty(Type nodeType, int minimumCount)
    {
        using var world = World.CreateWorld();
        var node = Activator.CreateInstance(nodeType, world, "Node")!;
        var properties = nodeType
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.DeclaringType != typeof(Node) && p.CanRead && p.CanWrite)
            .Where(p => !_excluded.Contains(p.Name))
            .ToArray();
        Assert.IsGreaterThanOrEqualTo(minimumCount, properties.Length);

        var expected = properties.ToDictionary(p => p.Name, p => p.GetValue(node));
        for (var i = 0; i < properties.Length; ++i)
        {
            var property = properties[i];
            var value = CreateValue(property.PropertyType, expected[property.Name], i + 1);
            Assert.AreNotEqual(expected[property.Name], value, property.Name);
            property.SetValue(node, value);
            expected[property.Name] = value;

            foreach (var p in properties)
            {
                Assert.AreEqual(
                    expected[p.Name],
                    p.GetValue(node),
                    $"{p.Name} after setting {property.Name}"
                );
            }
        }
    }

    private static object CreateValue(Type type, object? current, int seed)
    {
        if (type == typeof(bool))
        {
            return !(bool)current!;
        }
        if (type == typeof(float))
        {
            return seed + 0.5f;
        }
        if (type == typeof(string))
        {
            return $"Value{seed}";
        }
        if (type == typeof(Vector2))
        {
            return new Vector2(seed * 0.01f, seed * 0.02f);
        }
        if (type == typeof(Vector3))
        {
            return new Vector3(seed, 0, 1);
        }
        if (type == typeof(Color4))
        {
            return new Color4(seed * 0.01f, 0.25f, 0.5f, 1);
        }
        if (type.IsEnum)
        {
            return Enum.GetValues(type).Cast<object>().First(v => !v.Equals(current));
        }
        // Only the identity matters, so the resources need no graphics context
        Assert.IsTrue(type.IsClass, $"Add a value for {type}.");
        var instance = RuntimeHelpers.GetUninitializedObject(type);
        GC.SuppressFinalize(instance);
        return instance;
    }
}
