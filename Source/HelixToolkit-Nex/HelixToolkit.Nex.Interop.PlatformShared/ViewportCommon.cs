using System.Numerics;
using HelixToolkit.Nex.Engine;
using HelixToolkit.Nex.Engine.CameraControllers;
using HelixToolkit.Nex.Interop;
using HelixToolkit.Nex.Rendering;
using Size = HelixToolkit.Nex.Maths.Size;
#if HxWPF
using System.ComponentModel;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace HelixToolkit.Nex.Wpf;

#elif HxWinUI
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace HelixToolkit.Nex.WinUI;

#elif HxAvalonia
namespace HelixToolkit.Nex.Avalonia;

#else
#error Unknown framework
#endif

public partial class HelixViewport
{
    private ViewportRenderingEventArgs? _renderArgs;
    private PickingResult _pickResult = default;

    private Engine.Engine? _engine;
    private IViewportClient? _viewportClient;
    private ICameraController? _cameraController;
    private Vector2 _pointerLocation = new(-1, -1);
    protected bool IsContextValid => _engine is not null && _renderContext is not null;
    protected bool CanHandleInput =>
        IsContextValid && _viewportClient is not null && _cameraController is not null;

    /// <summary>Tracks which camera action (if any) is currently being driven by a mouse drag.</summary>
    private enum ActiveDragAction
    {
        None,
        Rotate,
        Pan,
    }

    /// <summary>Per-viewport render context (window size, camera, final output texture).</summary>
    private RenderContext? _renderContext;

    /// <summary>
    /// Gets the current rendering context associated with this instance.
    /// </summary>
    public RenderContext? RenderContext => _renderContext;
    private ActiveDragAction _activeDrag = ActiveDragAction.None;

    public bool ActiveDrag => _activeDrag != ActiveDragAction.None;

    /// <summary>
    /// Raised each frame after <see cref="IViewportClient.Update"/> but before rendering.
    /// This is a <b>read-only notification</b>; use <see cref="ViewportClient"/> to
    /// provide the camera and scene data.
    /// </summary>
    public event EventHandler<ViewportRenderingEventArgs>? BeforeRender;

    private void SetCameraController(ICameraController? controller)
    {
        _cameraController = controller;
    }

    /// <summary>
    /// Resolves which camera action a pressed button should trigger based on the
    /// current <see cref="RotateMouseButton"/> and <see cref="PanMouseButton"/> bindings.
    /// Returns <see cref="ActiveDragAction.None"/> if the button is not bound.
    /// </summary>
    private ActiveDragAction ResolveDragAction(ViewportMouseButton pressedButton)
    {
        if (pressedButton == ViewportMouseButton.None)
            return ActiveDragAction.None;

        // Rotate takes priority when both are bound to the same button.
        if (pressedButton == RotateMouseButton)
            return ActiveDragAction.Rotate;
        if (pressedButton == PanMouseButton)
            return ActiveDragAction.Pan;

        return ActiveDragAction.None;
    }

    /// <summary>
    /// Called by platform-specific code when a mouse button is pressed.
    /// </summary>
    private void HandlePointerPressed(ViewportMouseButton button, float x, float y)
    {
        if (!CanHandleInput)
            return;
        var action = ResolveDragAction(button);
        if (action == ActiveDragAction.None)
            return;

        _activeDrag = action;
        var hitted = _renderContext!.TryPick((int)x, (int)y, out _pickResult);
        switch (action)
        {
            case ActiveDragAction.Rotate:
                _cameraController!.OnRotateBegin(x, y, hitted ? _pickResult.WorldPosition : null);
                break;
            case ActiveDragAction.Pan:
                _cameraController!.OnPanBegin(x, y, hitted ? _pickResult.WorldPosition : null);
                break;
        }
    }

    /// <summary>
    /// Called by platform-specific code when a mouse button is released.
    /// </summary>
    private void HandlePointerReleased(ViewportMouseButton button)
    {
        // Only end the drag if the released button matches the action that started it.
        var action = ResolveDragAction(button);
        if (action == _activeDrag)
        {
            _activeDrag = ActiveDragAction.None;
        }
    }

    /// <summary>
    /// Called by platform-specific code when the pointer moves.
    /// </summary>
    private void HandlePointerMoved(float x, float y)
    {
        _pointerLocation = new Vector2(x, y);
        if (!CanHandleInput || _activeDrag == ActiveDragAction.None)
            return;

        switch (_activeDrag)
        {
            case ActiveDragAction.Rotate:
                _cameraController!.OnRotateDelta(x, y);
                break;
            case ActiveDragAction.Pan:
                _cameraController!.OnPanDelta(x, y);
                break;
        }
    }

    private void ResetPointerLocation()
    {
        _pointerLocation = new Vector2(-1, -1);
    }

    /// <summary>
    /// Called by platform-specific code when the mouse wheel scrolls.
    /// </summary>
    private void HandleMouseWheel(float delta)
    {
        if (!CanHandleInput)
            return;

        _cameraController!.OnZoomDelta(delta);
    }

    /// <summary>
    /// Called by platform-specific code when the pointer leaves the control.
    /// </summary>
    private void HandlePointerExited()
    {
        _activeDrag = ActiveDragAction.None;
    }

    private void UpdateViewportSize(float width, float height)
    {
        if (!CanHandleInput)
            return;

        _cameraController!.ViewportWidth = width;
        _cameraController!.ViewportHeight = height;
    }

    /// <summary>
    /// Renders and submits this viewport.
    /// </summary>
    /// <param name="compositionTime">
    /// The time the UI framework passes to all viewports of a display refresh, so they share
    /// <c>Engine.Frame</c>. If <c>null</c>, this viewport starts a frame of its own.
    /// </param>
    private bool Render(float width, float height, TextureHandle target, TimeSpan? compositionTime)
    {
        // Pull per-frame data from the viewport client
        if (!IsContextValid || _renderArgs is null || _viewportClient is null)
            return false;

        var dataProvider = _viewportClient.DataProvider;

        if (dataProvider is null)
            return false;

        // Before the client update, which can use Engine.Frame to update a shared scene once per frame
        if (compositionTime is { } time)
        {
            Engine!.BeginFrame(time);
        }
        else
        {
            Engine!.BeginFrame();
        }

        // Compute delta time
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        float delta =
            _lastTimestamp == 0
                ? 0f
                : (float)(now - _lastTimestamp) / System.Diagnostics.Stopwatch.Frequency;
        _lastTimestamp = now;
        _renderArgs.DeltaTime = delta;
        _renderContext!.WindowSize = new Size((int)ActualWidth, (int)ActualHeight);
        _cameraController?.Update(delta);

        var camera = _viewportClient.Update(_renderContext, delta);
        // Notify optional subscribers (read-only)
        BeforeRender?.Invoke(this, _renderArgs);

        _renderContext!.Update(camera);
        _renderContext!.SetPointer(_pointerLocation);

        // The callbacks may have changed resources. Without this, the changes would be applied a frame late.
        Engine!.ProcessEvents();

        // Render offscreen
        var cmdBuf = Engine!.RenderOffscreen(_renderContext, dataProvider, target);
#if HxWPF
        Engine!.Submit(cmdBuf, TextureHandle.Null);
#elif HxWinUI
        Engine!.Submit(cmdBuf, TextureHandle.Null, _vulkanSyncInfo);
#elif HxAvalonia
        // On Windows _frameSyncInfo is D3D11SharedFence when the Vulkan queue owns the keyed-mutex
        // handoff, or None when the D3D11 fallback brackets this submit with IDXGIKeyedMutex. On
        // Linux it carries the external semaphores used to serialize with the compositor.
        Engine!.Submit(cmdBuf, TextureHandle.Null, _frameSyncInfo);
#else
#error Unknown framework
#endif
        return true;
    }
}
