using HelixToolkit.Nex.ECS;
using HelixToolkit.Nex.Geometries;
using HelixToolkit.Nex.Maths;
using HelixToolkit.Nex.Rendering.Components;
using HelixToolkit.Nex.Scene;
using Microsoft.Extensions.DependencyInjection;

namespace HelixToolkit.Nex.Engine.Tests;

[TestClass]
public sealed class MeshBoundTests
{
    private MockContext _context = null!;
    private ServiceProvider _services = null!;
    private ResourceManager _resources = null!;
    private World _world = null!;

    [TestInitialize]
    public void Setup()
    {
        _context = new MockContext();
        Assert.AreEqual(ResultCode.Ok, _context.Initialize());
        _services = new ServiceCollection().AddSingleton<IContext>(_context).BuildServiceProvider();
        _resources = new ResourceManager(_services);
        Assert.AreEqual(ResultCode.Ok, _resources.Initialize());
        _world = World.CreateWorld();
    }

    [TestCleanup]
    public void Cleanup()
    {
        _world.Dispose();
        _resources.Dispose();
        _services.Dispose();
        _context.Dispose();
    }

    /// <summary>Adds a unit box to the node.</summary>
    private void AddBox(Node node)
    {
        var builder = new MeshBuilder(true, true, true);
        builder.AddBox(Vector3.Zero, 1f, 1f, 1f);
        var geometry = builder.ToGeometry();
        _resources.Geometries.Add(geometry);
        var info = new MeshDrawInfo(geometry, _resources.PBRPropertyManager.Create("PBR"));
        Assert.IsTrue(info.Valid);
        node.Entity.Set(info);
    }

    private static Node AddChild(Node parent, Vector3 translation)
    {
        var node = new Node(parent.World, "Child");
        node.Transform = new Transform { Translation = translation };
        parent.AddChild(node);
        return node;
    }

    [TestMethod]
    public void GetMeshBound_MeasuresOnlyTheSubtree()
    {
        var root = new Node(_world, "Root");
        AddBox(AddChild(root, new Vector3(100, 0, 0))); // Sibling of the model
        var model = AddChild(root, new Vector3(10, 0, 0));
        AddBox(model);
        AddBox(AddChild(AddChild(model, new Vector3(0, 2, 0)), new Vector3(0, 3, 0)));
        _world.SortSceneNodes();
        _world.UpdateTransforms();

        var bound = model.GetMeshBound();

        Assert.IsTrue(Vector3.Distance(new Vector3(9.5f, -0.5f, -0.5f), bound.Minimum) < 1e-4f, $"{bound}");
        Assert.IsTrue(Vector3.Distance(new Vector3(10.5f, 5.5f, 0.5f), bound.Maximum) < 1e-4f, $"{bound}");
    }

    [TestMethod]
    public void GetMeshBound_WithoutMeshes_IsEmpty()
    {
        var root = new Node(_world, "Root");
        AddBox(AddChild(root, Vector3.Zero));
        var empty = AddChild(root, Vector3.Zero);

        Assert.IsTrue(empty.GetMeshBound().IsEmpty);
    }
}
