using System.Numerics;
using Crater;

namespace CncSimulator;

/// <summary>
/// Creates the volume that a tool passes through during a straight move.
/// </summary>
/// <remarks>
/// For a convex tool it is exactly the convex hull of the tool at the start and at the end. So a move needs
/// one cut, no matter how long it is, and leaves no steps behind.
/// </remarks>
internal static class SweptVolume
{
    /// <param name="outline">The points from <see cref="MillingTool.CreateOutline"/>.</param>
    /// <param name="from">Where the tip starts.</param>
    /// <param name="to">Where the tip ends.</param>
    public static Mesh Create(ReadOnlySpan<Vector3> outline, Vector3 from, Vector3 to)
    {
        var points = new Vector3[outline.Length * 2];
        for (var i = 0; i < outline.Length; ++i)
        {
            points[i] = outline[i] + from;
            points[outline.Length + i] = outline[i] + to;
        }
        return Cpu.ConvexHull(points);
    }
}
