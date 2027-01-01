using System.Numerics;
using Crater;
using HelixToolkit.Nex;
using HelixToolkit.Nex.Engine;
using HelixToolkit.Nex.Geometries;
using HelixToolkit.Nex.Lights;
using HelixToolkit.Nex.Material;
using HelixToolkit.Nex.Maths;
using HelixToolkit.Nex.Scene;
using HelixToolkit.Nex.Shaders;
using HelixToolkit.Nex.Shaders.Frag;

namespace CraterCutting;

/// <summary>The demo scene: a body, the see-through tool and a floor.</summary>
internal sealed partial class CraterCuttingDemo
{
    /// <summary>How far the halves of a split are moved apart.</summary>
    private const float SplitGap = 0.6f;

    private static readonly Vector4 _bodyColor = new(0.12f, 0.3f, 0.5f, 1f);
    private static readonly Vector4 _toolColor = new(0.9f, 0.35f, 0.05f, 1f);

    private readonly List<ToolShape> _tools = [];
    private Node? _root;
    private MeshNode? _toolNode;
    private MeshCutter? _cutter;
    private CutPart? _main;
    private CutPart? _front;

    private sealed record ToolShape(string Name, Geometry Geometry, Mesh Mesh);

    /// <summary>
    /// A mesh in the scene that shows a result. Its geometry is dynamic, so that it can be filled again.
    /// </summary>
    private sealed record CutPart(MeshNode Node, Geometry Geometry)
    {
        public void Show(Mesh? mesh)
        {
            Node.Enabled = mesh is { TriangleCount: > 0 };
            if (Node.Enabled)
            {
                mesh!.CopyTo(Geometry);
            }
        }
    }

    private void BuildScene()
    {
        var world = _worldDataProvider!.World;
        _root = new Node(world, "Root");

        // The vertex colors go through the cut, so every new surface has the color of the tool
        var bodyBuilder = new MeshBuilder(true, true);
        bodyBuilder.AddBox(Vector3.Zero, 4f, 3f, 3f);
        var body = CreateGeometry(bodyBuilder, _bodyColor).ToCraterMesh();
        _cutter = new MeshCutter(body);
        _main = AddPart("Body", body);
        _front = AddPart("Front half", body);
        _front.Node.Enabled = false;

        var ball = new MeshBuilder(true, true);
        ball.AddSphere(Vector3.Zero, 1f, 64, 32);
        AddTool("Ball", ball);
        var drill = new MeshBuilder(true, true);
        // Crater needs closed tools, so the ends have to be capped
        drill.AddCylinder(new Vector3(0, -3f, 0), new Vector3(0, 3f, 0), 0.6f, 64, true, true);
        AddTool("Drill", drill);
        var block = new MeshBuilder(true, true);
        block.AddBox(Vector3.Zero, 1.6f, 1.6f, 1.6f);
        AddTool("Block", block);

        var toolMaterial = CreateMaterial(0f);
        toolMaterial.Albedo = new Color4(_toolColor.X, _toolColor.Y, _toolColor.Z, 1f);
        toolMaterial.Opacity = 0.25f;
        _toolNode = new MeshNode(world, "Tool")
        {
            Geometry = _tools[0].Geometry,
            MaterialProperties = toolMaterial,
            IsTransparent = true,
            Hitable = false,
            CastShadow = false,
        };
        _root.AddChild(_toolNode);

        var floorBuilder = new MeshBuilder(true, true);
        floorBuilder.AddBox(new Vector3(0, -2.6f, 0), 24f, 0.2f, 24f);
        var floor = CreateGeometry(floorBuilder, new Vector4(0.08f, 0.08f, 0.09f, 1f));
        _engine!.Add(floor);
        _root.AddChild(
            new MeshNode(world, "Floor") { Geometry = floor, MaterialProperties = CreateMaterial(1f) }
        );

        _root.AddChild(
            new DirectionalLightNode(world, "Sun")
            {
                Direction = Vector3.Normalize(new Vector3(-0.5f, -1.2f, 0.8f)),
                Color = new Color4(1f, 0.97f, 0.9f, 1f),
                Intensity = 2f,
            }
        );
        // Lights the inside of the cuts. Only the sun (light 0) casts shadows.
        _root.AddChild(
            new DirectionalLightNode(world, "Fill light")
            {
                Direction = Vector3.Normalize(new Vector3(-0.3f, -0.4f, 1f)),
                Color = new Color4(0.8f, 0.9f, 1f, 1f),
                Intensity = 0.8f,
            }
        );
    }

    private static Geometry CreateGeometry(MeshBuilder builder, Vector4 color)
    {
        var geometry = builder.ToGeometry();
        for (var i = 0; i < geometry.Vertices.Count; ++i)
        {
            geometry.VertexColors.Add(color);
        }
        return geometry;
    }

    private PBRMaterialProperties CreateMaterial(float vertexColorMix)
    {
        var material = _engine!.ResourceManager.PBRPropertyManager.Create(PBRShadingMode.PBR)!;
        material.Metallic = 0.1f;
        material.Roughness = 0.45f;
        material.Ao = 1f;
        material.Opacity = 1f;
        material.VertexColorMix = vertexColorMix;
        return material;
    }

    private CutPart AddPart(string name, Mesh mesh)
    {
        var geometry = mesh.ToGeometry(isDynamic: true);
        _engine!.Add(geometry);
        var node = new MeshNode(_worldDataProvider!.World, name)
        {
            Geometry = geometry,
            MaterialProperties = CreateMaterial(1f),
        };
        _root!.AddChild(node);
        return new CutPart(node, geometry);
    }

    private void AddTool(string name, MeshBuilder builder)
    {
        var geometry = CreateGeometry(builder, _toolColor);
        _engine!.Add(geometry);
        _tools.Add(new ToolShape(name, geometry, geometry.ToCraterMesh()));
    }

    private void UpdateToolNode()
    {
        // A split uses only the plane through the tool
        _toolNode!.Enabled = _showTool && _operation != CutOperation.Split;
        _toolNode.Transform.Translation = _tool.Position;
        _toolNode.Transform.Rotation = _tool.Rotation;
        _toolNode.Transform.Scale = new Vector3(_tool.Size);
        _toolNode.NotifyTransformChanged();
    }

    private void ShowResult(CutResult result)
    {
        _main!.Show(result.Main);
        _front!.Show(result.Front);
        _front.Node.Transform.Translation = _tool.Up * SplitGap;
        _front.Node.NotifyTransformChanged();
    }
}
