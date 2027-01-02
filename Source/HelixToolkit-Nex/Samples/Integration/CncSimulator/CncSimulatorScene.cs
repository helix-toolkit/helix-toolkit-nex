using System.Numerics;
using HelixToolkit.Nex;
using HelixToolkit.Nex.Engine;
using HelixToolkit.Nex.Geometries;
using HelixToolkit.Nex.Graphics;
using HelixToolkit.Nex.Lights;
using HelixToolkit.Nex.Material;
using HelixToolkit.Nex.Maths;
using HelixToolkit.Nex.Scene;
using HelixToolkit.Nex.Shaders;
using HelixToolkit.Nex.Shaders.Frag;

namespace CncSimulator;

/// <summary>
/// The machine: the table moves along Y, the carriage along X, and the spindle on it along Z.
/// </summary>
internal sealed partial class CncSimulatorDemo
{
    private const float TableThickness = 8f;
    private const float HolderLength = 14f;

    private static readonly Vector4 _rapidColor = new(1f, 0.25f, 0.1f, 1f);
    private static readonly Vector4 _feedColor = new(0.1f, 0.9f, 0.35f, 1f);

    /// <summary>Positions are in millimeters. The moving parts are at the origin when the tool is at X0 Y0 Z0.</summary>
    private Node? _root;
    private Node? _table;
    private Node? _carriage;
    private Node? _spindle;
    private Node? _frame;
    private Node? _spindleBody;
    private Node? _carriagePlate;
    private MeshNode? _tablePlate;
    private MeshNode? _bed;
    private MeshNode? _bridge;
    private MeshNode? _leftColumn;
    private MeshNode? _rightColumn;
    private LineNode? _pathNode;

    private Geometry? _stockGeometry;
    private Geometry? _toolGeometry;
    private Geometry? _pathGeometry;
    private MeshNode? _stockNode;
    private MeshNode? _toolNode;
    private MillingTool? _shownTool;

    private bool _showMachine = true;
    private bool _showPath = true;

    private void BuildScene()
    {
        var world = _worldDataProvider!.World;
        var scene = new Node(world, "Scene");
        // G-code has +Z up, but the camera has +Y up
        _root = AddNode(scene, "Machine");
        _root.Transform.Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitX, -MathF.PI / 2f);
        _root.NotifyTransformChanged();

        var engine = _engine!;
        var cubeBuilder = new MeshBuilder(true, true);
        cubeBuilder.AddBox(Vector3.Zero, 1f, 1f, 1f);
        var cube = cubeBuilder.ToGeometry();
        engine.Add(cube);
        var cylinderBuilder = new MeshBuilder(true, true);
        cylinderBuilder.AddCylinder(Vector3.Zero, Vector3.UnitZ, 1f, 48, true, true);
        var cylinder = cylinderBuilder.ToGeometry();
        engine.Add(cylinder);

        var paint = CreateMaterial(new Color4(0.3f, 0.32f, 0.35f, 1f), 0.1f, 0.5f);
        var dark = CreateMaterial(new Color4(0.06f, 0.065f, 0.075f, 1f), 0.1f, 0.6f);
        var steel = CreateMaterial(new Color4(0.22f, 0.23f, 0.25f, 1f), 0.5f, 0.35f);

        _table = AddNode(_root, "Table");
        _tablePlate = AddMesh(_table, "Table plate", cube, steel);
        _stockGeometry = new Geometry(Topology.Triangle, true);
        _pathGeometry = new Geometry(Topology.Line, true);
        _toolGeometry = new Geometry(Topology.Triangle, true);

        _frame = AddNode(_root, "Frame");
        _bed = AddMesh(_frame, "Bed", cube, dark);
        _leftColumn = AddMesh(_frame, "Left column", cube, paint);
        _rightColumn = AddMesh(_frame, "Right column", cube, paint);
        _bridge = AddMesh(_frame, "Bridge", cube, paint);

        _carriage = AddNode(_root, "Carriage");
        _carriagePlate = AddMesh(_carriage, "Carriage plate", cube, dark);
        Place(_carriagePlate, new Vector3(0f, 23f, 105f), new Vector3(48f, 10f, 70f));

        _spindle = AddNode(_carriage, "Spindle");
        _spindleBody = AddNode(_spindle, "Spindle body");
        Place(AddMesh(_spindleBody, "Holder", cylinder, steel), Vector3.Zero, new Vector3(10f, 10f, HolderLength));
        Place(
            AddMesh(_spindleBody, "Motor", cylinder, paint),
            new Vector3(0f, 0f, HolderLength),
            new Vector3(17f, 17f, 70f)
        );

        scene.AddChild(
            new DirectionalLightNode(world, "Sun")
            {
                Direction = Vector3.Normalize(new Vector3(-0.6f, -1.2f, -0.5f)),
                Color = new Color4(1f, 0.97f, 0.9f, 1f),
                Intensity = 1.3f,
            }
        );
        // Lights the sides that are in the shadow. Only the sun (light 0) casts shadows.
        scene.AddChild(
            new DirectionalLightNode(world, "Fill light")
            {
                Direction = Vector3.Normalize(new Vector3(0.5f, -0.6f, -0.9f)),
                Color = new Color4(0.8f, 0.9f, 1f, 1f),
                Intensity = 0.5f,
            }
        );
    }

    private Node AddNode(Node parent, string name)
    {
        var node = new Node(_worldDataProvider!.World, name);
        parent.AddChild(node);
        return node;
    }

    private MeshNode AddMesh(Node parent, string name, Geometry geometry, PBRMaterialProperties material)
    {
        var node = new MeshNode(_worldDataProvider!.World, name)
        {
            Geometry = geometry,
            MaterialProperties = material,
            Hitable = false,
        };
        parent.AddChild(node);
        return node;
    }

    private PBRMaterialProperties CreateMaterial(Color4 color, float metallic, float roughness, float vertexColorMix = 0f)
    {
        var material = _engine!.ResourceManager.PBRPropertyManager.Create(PBRShadingMode.PBR)!;
        material.Albedo = color;
        material.Metallic = metallic;
        material.Roughness = roughness;
        material.Ao = 1f;
        material.Opacity = 1f;
        material.VertexColorMix = vertexColorMix;
        return material;
    }

    private static void Place(Node node, Vector3 position, Vector3 scale)
    {
        node.Transform.Translation = position;
        node.Transform.Scale = scale;
        node.NotifyTransformChanged();
    }

    private static void Move(Node node, Vector3 position)
    {
        node.Transform.Translation = position;
        node.NotifyTransformChanged();
    }

    /// <summary>Fits the machine to the stock and draws the path of the tool.</summary>
    private void ShowProgram(GCodeProgram program)
    {
        var size = program.StockSize;
        var tableTop = -size.Z;
        var tableSize = new Vector3(size.X + 80f, size.Y + 60f, TableThickness);
        Place(_tablePlate!, new Vector3(0f, 0f, tableTop - TableThickness / 2f), tableSize);

        var columnX = tableSize.X / 2f + 20f;
        var bottom = tableTop - TableThickness - 1f;
        var bridgeZ = 120f;
        Place(
            _bed!,
            new Vector3(0f, 0f, bottom - 6f),
            new Vector3(columnX * 2f + 24f, tableSize.Y + size.Y + 40f, 12f)
        );
        var columnSize = new Vector3(20f, 40f, bridgeZ - bottom + 20f);
        var columnZ = bottom + columnSize.Z / 2f;
        Place(_leftColumn!, new Vector3(-columnX, 44f, columnZ), columnSize);
        Place(_rightColumn!, new Vector3(columnX, 44f, columnZ), columnSize);
        Place(_bridge!, new Vector3(0f, 44f, bridgeZ), new Vector3(columnX * 2f - 20f, 30f, 36f));

        var path = _pathGeometry!;
        path.Vertices.Clear();
        path.VertexColors.Clear();
        foreach (var move in program.Moves)
        {
            var color = move.IsRapid ? _rapidColor : _feedColor;
            path.Vertices.Add(move.From.ToVector4(1f));
            path.Vertices.Add(move.To.ToVector4(1f));
            path.VertexColors.Add(color);
            path.VertexColors.Add(color);
        }
        path.MarkDirty(GeometryBufferType.Vertex | GeometryBufferType.VertexColor);
        path.UpdateBounds();
        if (_pathNode is null)
        {
            _engine!.Add(path);
            _pathNode = new LineNode(_worldDataProvider!.World, "Tool path")
            {
                Geometry = path,
                Hitable = false,
            };
            _table!.AddChild(_pathNode);
        }
        _shownTool = null;
        UpdateMachineNodes();
    }

    private void ShowStock(PaintedMesh mesh)
    {
        if (_stockNode is not null)
        {
            _stockNode.Enabled = !mesh.IsEmpty;
        }
        if (mesh.IsEmpty)
        {
            return;
        }
        mesh.Show(_stockGeometry!);
        if (_stockNode is null)
        {
            _engine!.Add(_stockGeometry!);
            _stockNode = AddMesh(
                _table!,
                "Stock",
                _stockGeometry!,
                CreateMaterial(new Color4(1f, 1f, 1f, 1f), 0.3f, 0.4f, 1f)
            );
        }
    }

    private void ShowTool(MillingTool tool)
    {
        if (tool == _shownTool)
        {
            return;
        }
        _shownTool = tool;
        tool.CreateMesh().Show(_toolGeometry!);
        if (_toolNode is null)
        {
            _engine!.Add(_toolGeometry!);
            _toolNode = AddMesh(
                _spindle!,
                "Tool",
                _toolGeometry!,
                CreateMaterial(new Color4(0.95f, 0.65f, 0.15f, 1f), 0.5f, 0.3f)
            );
        }
        Move(_spindleBody!, new Vector3(0f, 0f, tool.Length));
    }

    private void UpdateMachineNodes()
    {
        var position = _machine!.Position;
        if (_machine.Move is { } move)
        {
            ShowTool(move.Tool);
        }
        Move(_table!, new Vector3(0f, -position.Y, 0f));
        Move(_carriage!, new Vector3(position.X, 0f, 0f));
        Move(_spindle!, new Vector3(0f, 0f, position.Z));
        _frame!.Enabled = _showMachine;
        _carriagePlate!.Enabled = _showMachine;
        _spindleBody!.Enabled = _showMachine;
        _pathNode!.Enabled = _showPath;
    }
}
