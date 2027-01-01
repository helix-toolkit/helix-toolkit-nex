using System.Numerics;
using HelixToolkit.Nex.Engine.Cameras;
using HelixToolkit.Nex.Geometries;
using HelixToolkit.Nex.Graphics.Vulkan;
using HelixToolkit.Nex.Maths;
using HelixToolkit.Nex.Rendering;
using HelixToolkit.Nex.Rendering.Components;
using HelixToolkit.Nex.Rendering.Gizmos;
using HelixToolkit.Nex.Scene;
using TextureHandle = HelixToolkit.Nex.Handle<HelixToolkit.Nex.Graphics.Texture>;

namespace HelixToolkit.Nex.Engine.Tests;

/// <summary>Hovers and clicks gizmo handles that are rendered offscreen.</summary>
[TestClass]
[TestCategory("GPURequired")]
[TestCategory("Integration")]
public sealed class GizmoPickRenderingTests
{
    private const int Size = 192;
    private const float HandlePixels = 160;

    private sealed class Viewport(RenderContext context, TextureResource target, PerspectiveCamera camera)
    {
        public RenderContext Context => context;
        public TextureResource Target => target;
        public PerspectiveCamera Camera => camera;

        /// <summary>Not reported while it is null, like in a viewport that the pointer never was over.</summary>
        public Vector2? Pointer { get; set; }

        public Vector2 Project(Vector3 position)
        {
            var clip = Vector4.Transform(new Vector4(position, 1), context.CameraParams.ViewProjection);
            return new Vector2(clip.X / clip.W * 0.5f + 0.5f, 0.5f - clip.Y / clip.W * 0.5f) * Size;
        }
    }

    private sealed class Scene : IDisposable
    {
        private readonly IContext _context;
        private readonly WorldDataProvider _world;
        private readonly GizmoInstanceHandle _gizmo;
        private readonly Node _gizmoNode;

        public Engine Engine { get; }
        public Node Target { get; }
        public LineNode Line { get; }
        public Viewport[] Viewports { get; }

        public GizmoHandleId? Highlighted
        {
            get
            {
                Assert.IsTrue(_gizmoNode.Entity.TryGet(out GizmoDrawInfo info));
                return info.HighlightedHandle;
            }
        }

        public Scene(GizmoMode mode, params Vector3[] cameraPositions)
        {
            _context = VulkanBuilder.CreateHeadless(new VulkanContextConfig { TerminateOnValidationError = true });
            Engine = EngineBuilder
                .Create(_context)
                .WithDefaultNodes(false)
                .RenderToCustomTarget(Format.RGBA_UN8)
                .Build();
            _world = Engine.CreateWorldDataProvider();
            Assert.IsTrue(_world.Initialize());

            Target = new Node(_world.World, "Target");
            _gizmoNode = new Node(_world.World, "Gizmo");
            var definition = new GizmoDefinition(
                mode,
                GizmoSpace.World,
                new GizmoHandleConfiguration(HandlePixels, GizmoOcclusionMode.AlwaysOnTop)
            );
            Assert.IsTrue(Engine.Gizmos.TryCreateGizmo(definition, out _gizmo));
            Assert.IsTrue(Engine.Gizmos.TrySetGizmo(_gizmoNode.Entity, _gizmo));
            Assert.IsTrue(Engine.Gizmos.BindTarget(_gizmo, new TransformManipulator(Target)));

            // Below the gizmo
            var geometry = new Geometry();
            geometry.Vertices.Add(new Vector4(-1, -2, 0, 1));
            geometry.Vertices.Add(new Vector4(1, -2, 0, 1));
            Engine.Add(geometry);
            Line = new LineNode(_world.World, "Line")
            {
                Geometry = geometry,
                Hitable = true,
                RenderSpace = RenderSpace.Screen,
                LineThickness = 10,
            };

            Viewports =
            [
                .. cameraPositions.Select(position =>
                {
                    var viewport = Engine.CreateRenderContext();
                    viewport.Initialize();
                    return new Viewport(
                        viewport,
                        _context.CreateRenderTarget2D(Format.RGBA_UN8, Size, Size, debugName: "Target"),
                        new PerspectiveCamera { Position = position, Target = Vector3.Zero, FarPlane = 100 }
                    );
                }),
            ];
            for (var i = 0; i < 3; ++i)
            {
                Frame();
            }
        }

        /// <summary>Renders all viewports and delivers the picks.</summary>
        public void Frame()
        {
            ICommandBuffer? commands = null;
            Engine.BeginFrame();
            foreach (var viewport in Viewports)
            {
                var size = new Size(Size, Size);
                viewport.Context.Update(size, viewport.Camera);
                if (viewport.Pointer is { } pointer)
                {
                    viewport.Context.SetPointer(pointer);
                }
                Engine.Gizmos.UpdateInstance(_gizmo, viewport.Context.CameraParams, size);
                commands = Engine.RenderOffscreen(viewport.Context, _world, viewport.Target, commands);
            }
            Engine.Submit(commands!, TextureHandle.Null);
            _context.WaitAll();
            Engine.BeginFrame();
        }

        /// <summary>Returns the pixel in the middle of a part of a handle that is easy to hit.</summary>
        public Vector2 GetHandlePixel(Viewport viewport, GizmoHandleId id)
        {
            // See vsGizmo.glsl: the arrow head, the knob at the end, and the ring between two axes
            var direction = id.Axis == GizmoAxis.Y ? Vector3.UnitY : Vector3.UnitX;
            var position = id.Mode switch
            {
                GizmoMode.Translate => 0.78f * direction,
                GizmoMode.Scale => 0.9f * direction,
                _ => 0.5f * Vector3.Normalize(new Vector3(1, 1, 0)),
            };
            var scale = new GizmoScreenScale(HandlePixels).ScreenScaleAt(
                Vector3.Zero,
                viewport.Context.CameraParams,
                Size
            );
            return viewport.Project(position * scale);
        }

        public PickingResponse Click(Viewport viewport, Vector2 pixel)
        {
            PickingResponse? response = null;
            var id = Engine.CreatePickingRequest(viewport.Context, pixel, r => response = r, routeGizmoPicks: true);
            Assert.AreNotEqual(RenderContext.InvalidPickingRequestId, id);
            Frame();
            Assert.IsNotNull(response);
            return response.Value;
        }

        public void Dispose()
        {
            _context.WaitAll();
            foreach (var viewport in Viewports)
            {
                viewport.Context.Dispose();
                viewport.Target.Dispose();
            }
            _world.Dispose();
            Engine.Dispose();
            _context.Dispose();
        }
    }

    private static readonly Vector3 _front = new(0, 0, 8);

    [TestMethod]
    [DataRow(GizmoMode.Translate, GizmoAxis.X)]
    [DataRow(GizmoMode.Translate, GizmoAxis.Y)]
    [DataRow(GizmoMode.Scale, GizmoAxis.X)]
    [DataRow(GizmoMode.Scale, GizmoAxis.Y)]
    [DataRow(GizmoMode.Rotate, GizmoAxis.Z)]
    public void HandleUnderThePointer_IsHighlighted(GizmoMode mode, GizmoAxis axis)
    {
        using var scene = new Scene(mode, _front);
        var viewport = scene.Viewports[0];
        var handle = new GizmoHandleId(mode, axis);
        Assert.IsNull(scene.Highlighted);

        viewport.Pointer = scene.GetHandlePixel(viewport, handle);
        scene.Frame();
        Assert.AreEqual(handle, scene.Highlighted);

        viewport.Pointer = new Vector2(4, 4); // Nothing there
        scene.Frame();
        Assert.IsNull(scene.Highlighted);

        viewport.Pointer = viewport.Project(new Vector3(0.5f, -2, 0)); // The line
        scene.Frame();
        Assert.IsNull(scene.Highlighted);
    }

    [TestMethod]
    public void HandleUnderThePointer_IsHighlighted_WithSeveralViewports()
    {
        using var scene = new Scene(GizmoMode.Translate, _front, new Vector3(3, 2, 7));
        foreach (var hovered in scene.Viewports)
        {
            foreach (var axis in new[] { GizmoAxis.X, GizmoAxis.Y })
            {
                var handle = new GizmoHandleId(GizmoMode.Translate, axis);
                foreach (var viewport in scene.Viewports)
                {
                    if (viewport == hovered)
                    {
                        viewport.Pointer = scene.GetHandlePixel(viewport, handle);
                    }
                    else if (viewport.Pointer is not null)
                    {
                        viewport.Pointer = new Vector2(-1, -1); // Left
                    }
                }
                for (var i = 0; i < 3; ++i)
                {
                    scene.Frame();
                    Assert.AreEqual(handle, scene.Highlighted);
                }
            }
        }
    }

    [TestMethod]
    public void Highlight_IsCleared_WhenThePointerLeavesTheViewport()
    {
        using var scene = new Scene(GizmoMode.Translate, _front, new Vector3(3, 2, 7));
        var (a, b) = (scene.Viewports[0], scene.Viewports[1]);
        var outside = new Vector2(-1, -1);
        var x = new GizmoHandleId(GizmoMode.Translate, GizmoAxis.X);
        var y = new GizmoHandleId(GizmoMode.Translate, GizmoAxis.Y);

        // Out of all viewports
        Hover(scene.GetHandlePixel(a, x), outside, x);
        Hover(outside, outside, null);

        // To the other viewport, next to the gizmo and onto another handle
        Hover(scene.GetHandlePixel(a, x), outside, x);
        Hover(outside, new Vector2(4, 4), null);
        Hover(scene.GetHandlePixel(a, x), outside, x);
        Hover(outside, scene.GetHandlePixel(b, y), y);

        // Out of all viewports during a drag
        scene.Click(b, scene.GetHandlePixel(b, y));
        Assert.IsTrue(scene.Engine.Gizmos.IsDragging);
        Hover(outside, outside, y);
        scene.Engine.Gizmos.EndDrag();
        Hover(outside, outside, null);

        void Hover(Vector2 pixelA, Vector2 pixelB, GizmoHandleId? expected)
        {
            a.Pointer = pixelA;
            b.Pointer = pixelB;
            scene.Frame();
            Assert.AreEqual(expected, scene.Highlighted);
        }
    }

    [TestMethod]
    [DataRow(GizmoAxis.X)]
    [DataRow(GizmoAxis.Y)]
    public void ClickOnAHandle_DragsTheTargetAlongItsAxis(GizmoAxis axis)
    {
        using var scene = new Scene(GizmoMode.Translate, _front);
        var viewport = scene.Viewports[0];
        var direction = axis == GizmoAxis.X ? Vector3.UnitX : Vector3.UnitY;
        var pixel = scene.GetHandlePixel(viewport, new GizmoHandleId(GizmoMode.Translate, axis));

        var response = scene.Click(viewport, pixel);
        Assert.IsTrue(scene.Engine.Gizmos.IsDragging);
        Assert.IsFalse(response.TryGetPickingResult(out _));

        // Both pixels are in the plane of the axis, which faces the camera
        Assert.IsTrue(viewport.Context.TryUnProject(pixel, out var start));
        var end = viewport.Project(direction);
        Assert.IsTrue(viewport.Context.TryUnProject(end, out var ray));
        Assert.IsTrue(scene.Engine.Gizmos.UpdateDrag(ray, out _));
        var startPosition = start.Position - start.Direction * (start.Position.Z / start.Direction.Z);
        var expected = direction * (1 - Vector3.Dot(startPosition, direction));
        Assert.IsTrue(
            Vector3.Distance(expected, scene.Target.Transform.Translation) < 1e-2f,
            $"{scene.Target.Transform.Translation} instead of {expected}"
        );
        scene.Engine.Gizmos.EndDrag();
    }

    [TestMethod]
    public void ClicksInSeveralViewports_HitWhatEachOneShows()
    {
        using var scene = new Scene(GizmoMode.Translate, _front, new Vector3(3, 2, 7));
        var handle = new GizmoHandleId(GizmoMode.Translate, GizmoAxis.X);
        var (a, b) = (scene.Viewports[0], scene.Viewports[1]);
        PickingResponse? first = null;
        PickingResponse? second = null;
        scene.Engine.CreatePickingRequest(a.Context, scene.GetHandlePixel(a, handle), r => first = r);
        scene.Engine.CreatePickingRequest(b.Context, b.Project(new Vector3(0.5f, -2, 0)), r => second = r);
        scene.Frame();

        Assert.IsNotNull(first);
        Assert.IsNotNull(second);
        var decoded = Utils.UnpackEntityId(first.Value.Data);
        Assert.AreEqual(EntityIdPickKind.Gizmo, decoded.Kind);
        Assert.AreEqual(handle, decoded.Handle);
        Assert.IsTrue(second.Value.TryGetPickingResult(out var hit));
        Assert.AreEqual(scene.Line.Entity, hit.Entity);
    }

    [TestMethod]
    public void ClickNextToTheGizmo_StartsNoDrag()
    {
        using var scene = new Scene(GizmoMode.Translate, _front);
        var viewport = scene.Viewports[0];

        var response = scene.Click(viewport, viewport.Project(new Vector3(0.5f, -2, 0)));
        Assert.IsFalse(scene.Engine.Gizmos.IsDragging);
        Assert.IsTrue(response.TryGetPickingResult(out var hit));
        Assert.AreEqual(scene.Line.Entity, hit.Entity);

        response = scene.Click(viewport, new Vector2(4, 4));
        Assert.IsFalse(scene.Engine.Gizmos.IsDragging);
        Assert.IsFalse(response.TryGetPickingResult(out _));
    }
}
