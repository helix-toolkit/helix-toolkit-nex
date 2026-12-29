using System.Numerics;
using HelixToolkit.Nex.ECS;
using HelixToolkit.Nex.Engine;
using HelixToolkit.Nex.Geometries;
using HelixToolkit.Nex.Lights;
using HelixToolkit.Nex.Maths;
using HelixToolkit.Nex.Scene;
using HelixToolkit.Nex.Shaders;
using HelixToolkit.Nex.Shaders.Frag;

namespace CrossSection;

/// <summary>
/// The demo scene: a shaft with a rotor in two ball bearings, along the x axis.
/// </summary>
internal sealed partial class CrossSectionDemo
{
    private const int BallCount = 12;
    private const int BoltCount = 8;

    private readonly Dictionary<Entity, string> _partNames = [];
    private readonly List<LineNode> _outlines = [];
    private Node? _root;
    private MeshNode? _shaft;
    private MeshNode? _band;
    private bool _showOutlines = true;

    private void BuildScene()
    {
        var world = _worldDataProvider!.World;
        _root = new Node(world, "Root");

        AddPart("Housing", new Vector3(0.12f, 0.3f, 0.5f), Pipe(-3f, 3f, 1.5f, 2f));
        AddPart(
            "End covers",
            new Vector3(0.45f, 0.47f, 0.5f),
            Pipe(-3.42f, -3.02f, 0.6f, 2f),
            Pipe(3.02f, 3.42f, 0.6f, 2f)
        );
        AddPart(
            "Outer races",
            new Vector3(0.75f, 0.55f, 0.15f),
            Pipe(-2.8f, -2.2f, 1.25f, 1.48f),
            Pipe(2.2f, 2.8f, 1.25f, 1.48f)
        );
        AddPart(
            "Inner races",
            new Vector3(0.7f, 0.3f, 0.1f),
            Pipe(-2.8f, -2.2f, 0.52f, 0.75f),
            Pipe(2.2f, 2.8f, 0.52f, 0.75f)
        );

        // The inverted pipe inside is a closed cavity. The caps leave it open.
        var cavity = Pipe(-0.9f, 0.9f, 0.8f, 1.1f);
        Invert(cavity);
        AddPart("Rotor", new Vector3(0.55f, 0.1f, 0.08f), Pipe(-1.2f, 1.2f, 0.52f, 1.35f), cavity);

        var shaft = new MeshBuilder(true, true, true);
        shaft.AddCylinder(new Vector3(-4.5f, 0, 0), new Vector3(4.5f, 0, 0), 0.5f, 48);
        _shaft = AddPart("Shaft", new Vector3(0.6f, 0.62f, 0.65f), shaft);

        var ball = new MeshBuilder(true, true, true);
        ball.AddSphere(Vector3.Zero, 0.24f, 24, 24);
        AddPart("Balls", new Vector3(0.8f, 0.8f, 0.85f), ball).Instancing = CreateRing(
            "Balls",
            BallCount,
            radius: 1f,
            x: 2.5f
        );

        var bolt = new MeshBuilder(true, true, true);
        bolt.AddCylinder(new Vector3(-0.1f, 0, 0), new Vector3(0.1f, 0, 0), 0.14f, 6);
        AddPart("Bolts", new Vector3(0.1f, 0.1f, 0.12f), bolt).Instancing = CreateRing(
            "Bolts",
            BoltCount,
            radius: 1.7f,
            x: 3.54f
        );

        // A sheet without thickness is not a closed mesh, so it has no cut surface to fill
        var band = new MeshBuilder(true, true, true);
        band.AddCylinder(new Vector3(-1f, 0, 0), new Vector3(1f, 0, 0), 2.2f, 64, false, false);
        _band = AddPart("Sheet band (open mesh)", new Vector3(0.1f, 0.4f, 0.15f), band);
        _band.HasCrossSectionCap = false;

        var floor = new MeshBuilder(true, true, true);
        floor.AddBox(new Vector3(0, -3f, 0), 24f, 0.2f, 24f);
        AddPart("Floor (never cut)", new Vector3(0.08f, 0.08f, 0.09f), floor).Clippable = false;

        _root.AddChild(
            new DirectionalLightNode(world, "Sun")
            {
                Direction = Vector3.Normalize(new Vector3(-0.5f, -1.2f, 0.8f)),
                Color = new Color4(1f, 0.97f, 0.9f, 1f),
                Intensity = 2f,
            }
        );

        // Lights the inside from the front. Only the sun (light 0) casts shadows.
        _root.AddChild(
            new DirectionalLightNode(world, "Fill light")
            {
                Direction = Vector3.Normalize(new Vector3(-0.3f, -0.4f, 1f)),
                Color = new Color4(0.8f, 0.9f, 1f, 1f),
                Intensity = 0.8f,
            }
        );

        AddOutlines();
    }

    private static MeshBuilder Pipe(float x0, float x1, float innerRadius, float outerRadius)
    {
        var builder = new MeshBuilder(true, true, true);
        builder.AddPipe(
            new Vector3(x0, 0, 0),
            new Vector3(x1, 0, 0),
            innerRadius * 2,
            outerRadius * 2,
            64
        );
        return builder;
    }

    /// <summary>Turns the surface inside out, which makes it the wall of a cavity.</summary>
    private static void Invert(MeshBuilder builder)
    {
        var indices = builder.TriangleIndices;
        for (var i = 0; i < indices.Count; i += 3)
        {
            (indices[i], indices[i + 1]) = (indices[i + 1], indices[i]);
        }
        for (var i = 0; i < builder.Normals!.Count; ++i)
        {
            builder.Normals[i] = -builder.Normals[i];
        }
    }

    private MeshNode AddPart(string name, Vector3 albedo, params ReadOnlySpan<MeshBuilder> shapes)
    {
        var builder = shapes[0];
        foreach (var shape in shapes[1..])
        {
            builder.Append(shape);
        }
        var geometry = builder.ToGeometry();
        _engine!.Add(geometry);

        var material = _engine!.ResourceManager.PBRPropertyManager.Create(PBRShadingMode.PBR);
        material!.Properties.Albedo = albedo;
        material.Properties.Metallic = 0.2f;
        material.Properties.Roughness = 0.45f;
        material.Properties.Ao = 1f;
        material.Properties.Opacity = 1f;
        material.NotifyUpdated();

        var node = new MeshNode(_worldDataProvider!.World, name)
        {
            Geometry = geometry,
            MaterialProperties = material,
        };
        _root!.AddChild(node);
        _partNames[node.Entity] = name;
        return node;
    }

    /// <summary>Places instances in a ring around the x axis, at both ends of the shaft.</summary>
    private Instancing CreateRing(string name, int count, float radius, float x)
    {
        var transforms = new List<InstanceTransform>(count * 2);
        for (var i = 0; i < count * 2; ++i)
        {
            var (sin, cos) = MathF.SinCos(MathF.Tau * i / count);
            transforms.Add(
                Instancing.Identity with
                {
                    Translation = new Vector3(i < count ? -x : x, cos * radius, sin * radius),
                }
            );
        }
        return _engine!.ResourceManager.InstancingManager.Create(false, name, transforms);
    }

    /// <summary>Adds a frame for each plane.</summary>
    private void AddOutlines()
    {
        // Lines are cut as well. Move the frame a bit to the kept side, so its own plane does not cut it.
        const float Extent = 3f;
        const float Lift = 0.01f;
        ReadOnlySpan<Vector2> corners = [new(-1, -1), new(1, -1), new(1, 1), new(-1, 1)];
        var geometry = new Geometry();
        for (var i = 0; i < corners.Length; ++i)
        {
            geometry.Vertices.Add(new Vector4(corners[i] * Extent, Lift, 1));
            geometry.Vertices.Add(new Vector4(corners[(i + 1) % corners.Length] * Extent, Lift, 1));
        }
        _engine!.Add(geometry);
        var nodes = _planes.Select(plane => new LineNode(_worldDataProvider!.World, plane.Name)
        {
            Geometry = geometry,
            LineThickness = 2f,
            Hitable = false,
        });
        foreach (var node in nodes)
        {
            _root!.AddChild(node);
            _outlines.Add(node);
        }
    }

    private void UpdateOutlines()
    {
        for (var i = 0; i < _planes.Length; ++i)
        {
            var node = _outlines[i];
            node.Enabled = _showOutlines && _planes[i].Enabled;
            node.LineColor =
                i == _activePlane ? new Color4(1f, 0.7f, 0.1f, 1f) : new Color4(0.5f, 0.5f, 0.5f, 1f);
            node.Transform.Translation = _planes[i].Origin;
            node.Transform.Rotation = _planes[i].Rotation;
            node.NotifyTransformChanged();
        }
    }
}
