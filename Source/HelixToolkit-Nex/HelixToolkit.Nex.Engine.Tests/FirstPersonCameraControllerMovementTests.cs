using HelixToolkit.Nex.Engine.CameraControllers;
using HelixToolkit.Nex.Engine.Cameras;

namespace HelixToolkit.Nex.Engine.Tests;

/// <summary>
/// The movement input of the first-person controllers must move the camera in the named direction as
/// seen on screen.
/// </summary>
[TestClass]
public class FirstPersonCameraControllerMovementTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void SetMovementInput_Strafe_MovesInViewDirection(bool walkaround)
    {
        Assert.AreEqual(1f, StrafeInViewSpace(walkaround, right: true), 1e-4f);
        Assert.AreEqual(-1f, StrafeInViewSpace(walkaround, right: false), 1e-4f);
    }

    // View-space X (positive is right on screen) of the camera after strafing for one second.
    private static float StrafeInViewSpace(bool walkaround, bool right)
    {
        var camera = new PerspectiveCamera
        {
            Position = new Vector3(3, 2, 5),
            Target = new Vector3(0, 1, 0),
        };
        var view = Matrix4x4.CreateLookAt(camera.Position, camera.Target, Vector3.UnitY);
        var controller = walkaround
            ? new WalkaroundCameraController(camera)
            : new FirstPersonCameraController(camera);
        controller.MoveSpeed = 1f;
        controller.SetMovementInput(left: !right, right: right);
        controller.Update(1f);
        return Vector3.Transform(camera.Position, view).X;
    }
}
