using HelixToolkit.Nex.Engine.CameraControllers;
using HelixToolkit.Nex.Engine.Cameras;

namespace HelixToolkit.Nex.Engine.Tests;

/// <summary>
/// PanSensitivity must scale the pan distance for every projection (issue #113), and its default must
/// keep the panned point under the cursor.
/// </summary>
[TestClass]
public class CameraControllerPanSensitivityTests
{
    private const float ViewportSize = 200;
    private const float PanPixels = 50;

    public static IEnumerable<object[]> Cases =>
        from controller in new[]
        {
            nameof(OrbitCameraController),
            nameof(TurntableCameraController),
            nameof(PanZoomCameraController),
        }
        from orthographic in new[] { false, true }
        select new object[] { controller, orthographic };

    private static float Pan(string controllerName, bool orthographic, float? sensitivity)
    {
        Camera camera = orthographic
            ? new OrthographicCamera { Width = 20f }
            : new PerspectiveCamera { Fov = MathF.PI / 2 };
        camera.Position = new Vector3(0, 0, 10);
        camera.Target = Vector3.Zero;
        ICameraController controller;
        switch (controllerName)
        {
            case nameof(OrbitCameraController):
                var orbit = new OrbitCameraController(camera);
                orbit.PanSensitivity = sensitivity ?? orbit.PanSensitivity;
                controller = orbit;
                break;
            case nameof(TurntableCameraController):
                var turntable = new TurntableCameraController(camera);
                turntable.PanSensitivity = sensitivity ?? turntable.PanSensitivity;
                controller = turntable;
                break;
            default:
                var panZoom = new PanZoomCameraController(camera);
                panZoom.PanSensitivity = sensitivity ?? panZoom.PanSensitivity;
                controller = panZoom;
                break;
        }
        controller.ViewportWidth = ViewportSize;
        controller.ViewportHeight = ViewportSize;
        controller.OnPanBegin(0, 0);
        controller.OnPanDelta(PanPixels, 0);
        return camera.Target.Length();
    }

    [TestMethod]
    [DynamicData(nameof(Cases))]
    public void Default_KeepsThePannedPointUnderTheCursor(string controller, bool orthographic)
    {
        // Both views are 20 units wide at the target, across 200 pixels.
        Assert.AreEqual(PanPixels * 20 / ViewportSize, Pan(controller, orthographic, null), 1e-3f);
    }

    [TestMethod]
    [DynamicData(nameof(Cases))]
    public void Sensitivity_ScalesThePanDistance(string controller, bool orthographic)
    {
        var distance = Pan(controller, orthographic, 1);
        Assert.AreEqual(distance * 2, Pan(controller, orthographic, 2), 1e-3f);
        Assert.AreEqual(distance * 0.2f, Pan(controller, orthographic, 0.2f), 1e-3f);
        Assert.AreEqual(0, Pan(controller, orthographic, 0), 1e-6f);
    }
}
