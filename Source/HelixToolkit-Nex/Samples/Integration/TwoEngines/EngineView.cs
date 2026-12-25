using System.Numerics;
using System.Runtime.InteropServices;
using HelixToolkit.Nex;
using HelixToolkit.Nex.Engine;
using HelixToolkit.Nex.Engine.Cameras;
using HelixToolkit.Nex.Geometries;
using HelixToolkit.Nex.Graphics;
using HelixToolkit.Nex.Lights;
using HelixToolkit.Nex.Material;
using HelixToolkit.Nex.Maths;
using HelixToolkit.Nex.Rendering;
using HelixToolkit.Nex.Scene;
using HelixToolkit.Nex.Shaders;
using HelixToolkit.Nex.Shaders.Frag;
using TextureHandle = HelixToolkit.Nex.Handle<HelixToolkit.Nex.Graphics.Texture>;

namespace TwoEngines;

/// <summary>
/// One viewport with everything it needs: a graphics context, an engine with its own geometries and
/// materials, event channel, and a world. Nothing is shared with another view.
/// <para>
/// The scene depends only on the frame number, so two runs draw the same images. It changes geometry,
/// materials and instancing all the time, because these changes travel over the event channel.
/// </para>
/// </summary>
internal sealed class EngineView : IDisposable
{
    private readonly int _variant;
    private readonly IContext _context;
    private readonly Engine _engine;

    public EventChannel Events => _engine.Events;
    private readonly RenderContext _renderContext;
    private readonly WorldDataProvider _world;
    private readonly PerspectiveCamera _camera;
    private readonly TextureResource _target = TextureResource.Null;
    private readonly Node _root;
    private readonly List<PBRMaterialProperties> _materials = [];
    private readonly Instancing _instancing;
    private MeshNode? _extraNode;
    private Geometry? _extraGeometry;
    private Size _size;
    private int _frame;

    /// <param name="context">The context of this view, which takes ownership of it.</param>
    /// <param name="variant">0 or 1. The scenes differ in the number and kind of resources.</param>
    /// <param name="size">The size of the viewport.</param>
    /// <param name="offscreen">Whether to draw to a texture for <see cref="ReadPixels"/> instead of
    /// the swapchain.</param>
    public EngineView(IContext context, int variant, Size size, bool offscreen)
    {
        _context = context;
        _variant = variant;
        _size = size;

        var builder = EngineBuilder.Create(context).WithDefaultNodes(!offscreen);
        if (offscreen)
        {
            builder.RenderToCustomTarget(Format.RGBA_UN8);
            _target = context.CreateRenderTarget2D(
                Format.RGBA_UN8,
                (uint)size.Width,
                (uint)size.Height,
                debugName: "TwoEngines_Target"
            );
        }
        _engine = builder.Build();
        _renderContext = _engine.CreateRenderContext();
        _renderContext.Initialize();
        _world = _engine.CreateWorldDataProvider();
        _world.Initialize();
        _camera = new PerspectiveCamera
        {
            Position = new Vector3(0, 6, -16),
            Target = Vector3.Zero,
            FarPlane = 100,
        };

        _root = new Node(_world.World, "Root");
        _root.AddChild(
            new DirectionalLightNode(_world.World, "Sun")
            {
                Direction = Vector3.Normalize(new Vector3(-1f, -1.5f, 1f)),
                Color = new Color4(1f, 1f, 1f, 1f),
                Intensity = 2.5f,
            }
        );
        // The numbers of geometries and materials differ, so an index of one engine is out of range or
        // means something else in the other.
        var count = variant == 0 ? 3 : 7;
        for (var i = 0; i < count; ++i)
        {
            AddMesh(
                AddGeometry(i),
                new Vector3((i - (count - 1) * 0.5f) * 2f, 2.5f, 0),
                AddMaterial(i)
            );
        }
        _instancing = _engine.ResourceManager.InstancingManager.Create(
            isDynamic: true,
            "Wave",
            CreateWave(0)
        );
        AddMesh(AddGeometry(variant), new Vector3(0, -2, 0), AddMaterial(1)).Instancing = _instancing;
    }

    public int FrameCount => _frame;

    /// <summary>
    /// Changes the scene and draws the next frame.
    /// </summary>
    public void RenderFrame()
    {
        ++_frame;
        Animate();
        _renderContext.Update(_size, _camera);
        _engine.BeginFrame();
        if (_target.Valid)
        {
            var commands = _engine.RenderOffscreen(_renderContext, _world, _target);
            _engine.Submit(commands, TextureHandle.Null);
        }
        else
        {
            _engine.Render(_renderContext, _world);
        }
    }

    public void Resize(Size size)
    {
        _size = size;
        _context.RecreateSwapchain(size.Width, size.Height);
    }

    /// <summary>
    /// Waits for the last frame and returns its RGBA pixels.
    /// </summary>
    public byte[] ReadPixels()
    {
        _engine.WaitForIdle();
        var pixels = new byte[_size.Width * _size.Height * 4];
        var pin = GCHandle.Alloc(pixels, GCHandleType.Pinned);
        try
        {
            var result = _context.Download(
                _target.Handle,
                new TextureRangeDesc
                {
                    Dimensions = new Dimensions((uint)_size.Width, (uint)_size.Height, 1),
                },
                pin.AddrOfPinnedObject(),
                (uint)pixels.Length
            );
            if (result != ResultCode.Ok)
            {
                throw new InvalidOperationException($"Reading the rendered image failed: {result}.");
            }
        }
        finally
        {
            pin.Free();
        }
        return pixels;
    }

    private void Animate()
    {
        // Incremental material updates
        for (var i = 0; i < _materials.Count; ++i)
        {
            _materials[i].Albedo = CreateColor(i, _frame);
        }
        // A material type change rebuilds the draws
        if (_frame % 8 == 0)
        {
            _materials[0].MaterialTypeName = (
                _frame % 16 == 0 ? PBRShadingMode.PBR : PBRShadingMode.Unlit
            ).ToString();
        }
        // Added and removed geometry moves the others within the shared index buffer
        if (_frame % 6 == 0)
        {
            RemoveExtraMesh();
            _extraGeometry = AddGeometry(_frame / 6);
            _extraNode = AddMesh(
                _extraGeometry,
                new Vector3(MathF.Sin(_frame) * 4, 0, 0),
                _materials[^1]
            );
        }
        _instancing.Transforms.Clear();
        _instancing.Transforms.AddAll(CreateWave(_frame));
        _instancing.MarkDirty();
    }

    private void RemoveExtraMesh()
    {
        if (_extraNode is null || _extraGeometry is null)
        {
            return;
        }
        _root.RemoveChild(_extraNode);
        _extraNode.Dispose();
        _extraNode = null;
        _engine.ResourceManager.Geometries.Remove(_extraGeometry);
    }

    private Geometry AddGeometry(int kind)
    {
        var mesh = new MeshBuilder(true, true, true);
        if ((kind + _variant) % 2 == 0)
        {
            mesh.AddBox(Vector3.Zero, 1.2f, 1.2f, 1.2f);
        }
        else
        {
            mesh.AddSphere(Vector3.Zero, 0.7f, 12 + kind % 5 * 4, 12);
        }
        var geometry = mesh.ToMesh().ToGeometry();
        if (!_engine.ResourceManager.Geometries.Add(geometry).Valid)
        {
            throw new InvalidOperationException("Adding a geometry failed.");
        }
        return geometry;
    }

    private PBRMaterialProperties AddMaterial(int index)
    {
        var material = _engine.ResourceManager.PBRPropertyManager.Create(PBRShadingMode.PBR);
        material.Albedo = CreateColor(index, 0);
        material.Roughness = 0.5f;
        material.Ao = 1;
        material.Opacity = 1;
        _materials.Add(material);
        return material;
    }

    private MeshNode AddMesh(Geometry geometry, Vector3 position, PBRMaterialProperties material)
    {
        var node = new MeshNode(_world.World, "Mesh")
        {
            Transform = new Transform { Translation = position },
            Geometry = geometry,
            MaterialProperties = material,
        };
        _root.AddChild(node);
        return node;
    }

    /// <summary>Reddish colors in one engine and bluish ones in the other.</summary>
    private Color4 CreateColor(int index, int frame)
    {
        var pulse = 0.5f + 0.4f * MathF.Sin(frame * 0.1f + index);
        return _variant == 0 ? new Color4(0.9f, pulse, 0.1f, 1) : new Color4(0.1f, pulse, 0.9f, 1);
    }

    private FastList<InstanceTransform> CreateWave(int frame)
    {
        var transforms = new FastList<InstanceTransform>();
        // The count changes too, it is part of the draw command
        var count = 6 + frame / 10 % 4;
        for (var i = 0; i < count; ++i)
        {
            var transform = Instancing.Identity;
            transform.Translation = new Vector3(
                (i - count * 0.5f) * 1.8f,
                MathF.Sin(frame * 0.1f + i),
                0
            );
            transforms.Add(transform);
        }
        return transforms;
    }

    public void Dispose()
    {
        _engine.WaitForIdle();
        _world.Dispose();
        _renderContext.Dispose();
        _target.Dispose();
        _engine.Dispose();
        _context.Dispose();
    }
}
