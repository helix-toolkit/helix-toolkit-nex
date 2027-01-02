using System.Numerics;
using Crater;

namespace CncSimulator;

internal enum ToolShape
{
    Flat,
    Ball,
    VBit,
    Drill,
}

/// <summary>
/// A rotating cutter. Its tip is at the origin and its axis points to +Z, like in a G-code program.
/// </summary>
/// <param name="Number">The number that the program uses after T.</param>
/// <param name="Shape">The shape of the tip.</param>
/// <param name="Diameter">The diameter in millimeters.</param>
/// <param name="TipAngle">The full angle of a pointed tip in degrees.</param>
internal sealed record MillingTool(int Number, ToolShape Shape, float Diameter, float TipAngle)
{
    private const int Sides = 32;
    private const int BallRings = 8;

    public float Radius => Diameter / 2f;

    /// <summary>Gets the height of the part that is not a cylinder.</summary>
    private float TipHeight =>
        Shape switch
        {
            ToolShape.Flat => 0f,
            ToolShape.Ball => Radius,
            _ => Radius / MathF.Tan(float.DegreesToRadians(TipAngle / 2f)),
        };

    /// <summary>Gets how far the tool sticks out of its holder. It is never shorter than the tip.</summary>
    public float Length => MathF.Max(40f, TipHeight + 10f);

    public string Name => $"T{Number} {Shape} {Diameter:0.##} mm";

    /// <summary>
    /// Gets points whose convex hull is the tool. Every tool here is convex, which makes
    /// <see cref="SweptVolume"/> simple.
    /// </summary>
    public Vector3[] CreateOutline()
    {
        List<Vector3> points = [];
        switch (Shape)
        {
            case ToolShape.Flat:
                AddRing(points, Radius, 0f);
                break;
            case ToolShape.Ball:
                points.Add(Vector3.Zero);
                for (var i = 1; i <= BallRings; ++i)
                {
                    var (sin, cos) = MathF.SinCos(MathF.PI / 2f * i / BallRings);
                    AddRing(points, Radius * sin, Radius * (1f - cos));
                }
                break;
            default:
                points.Add(Vector3.Zero);
                AddRing(points, Radius, TipHeight);
                break;
        }
        AddRing(points, Radius, Length);
        return [.. points];
    }

    /// <summary>Creates the mesh that shows the tool.</summary>
    public PaintedMesh CreateMesh()
    {
        using var hull = Cpu.ConvexHull(CreateOutline());
        return PaintedMesh.Create(hull, static (_, _, _) => Vector4.One);
    }

    private static void AddRing(List<Vector3> points, float radius, float z)
    {
        for (var i = 0; i < Sides; ++i)
        {
            var (sin, cos) = MathF.SinCos(MathF.Tau * i / Sides);
            points.Add(new Vector3(cos * radius, sin * radius, z));
        }
    }
}
