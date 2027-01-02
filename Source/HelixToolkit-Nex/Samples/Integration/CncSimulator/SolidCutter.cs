using System.Numerics;
using Crater;

namespace CncSimulator;

/// <summary>
/// Cuts a mesh thousands of times in a row without breaking it.
/// </summary>
/// <remarks>
/// Crater decides exactly where two meshes cross, but the vertices of the result are rounded to 32 bits. The
/// surfaces of neighboring moves are nearly the same, so they leave very thin triangles, which rounding can turn
/// into holes, and Crater refuses a mesh with holes. So every result is simplified, which removes these triangles,
/// and checked. If it is not closed, the cut is done again from the same stock with a tool whose size differs by a
/// few thousandths of a millimeter.
/// </remarks>
internal static class SolidCutter
{
    /// <summary>How much the tool grows in each attempt, in millimeters. Most cuts need only the first one.</summary>
    private static readonly float[] _nudges = [0f, 0.001f, -0.001f, 0.004f, -0.004f, 0.01f, -0.01f, 0.03f];

    private static readonly SimplifySettings _cleanup = new()
    {
        Triangles = 4, // As few as the error allows
        MaxError = 1e-5,
        MaxTurn = 20,
        OnEdges = true,
        KeepSeams = false,
    };

    /// <summary>
    /// Removes the volume that a tool passes through.
    /// </summary>
    /// <param name="stock">The mesh to cut. It stays as it is.</param>
    /// <param name="outline">The points from <see cref="MillingTool.CreateOutline"/>.</param>
    /// <param name="from">Where the tip starts.</param>
    /// <param name="to">Where the tip ends.</param>
    /// <param name="volume">The volume of the result.</param>
    /// <returns>A closed mesh, or <see langword="null"/> if no attempt has worked.</returns>
    public static Mesh? TryCut(Mesh stock, ReadOnlySpan<Vector3> outline, Vector3 from, Vector3 to, out double volume)
    {
        volume = 0;
        foreach (var nudge in _nudges)
        {
            Mesh? result = null;
            try
            {
                using var sweep = SweptVolume.Create(Grow(outline, nudge), from, to);
                result = Cpu.Subtract(stock, sweep);
                if (result.TriangleCount == 0)
                {
                    return result; // Nothing is left of the stock
                }
                using (var cut = result)
                {
                    result = null;
                    result = Cpu.Simplify(cut, _cleanup);
                }
                var report = Cpu.Inspect(result);
                if (report.Closed)
                {
                    volume = report.Volume;
                    return result;
                }
            }
            catch (CraterException)
            {
                // The next attempt has other coordinates
            }
            result?.Dispose();
        }
        return null;
    }

    /// <summary>Makes a tool larger on all sides, or smaller with a negative distance.</summary>
    public static Vector3[] Grow(ReadOnlySpan<Vector3> outline, float distance)
    {
        var result = outline.ToArray();
        for (var i = 0; i < result.Length; ++i)
        {
            var point = result[i];
            var radius = MathF.Sqrt(point.X * point.X + point.Y * point.Y);
            var scale = radius > 0f ? MathF.Max(0f, radius + distance) / radius : 1f;
            result[i] = new Vector3(point.X * scale, point.Y * scale, point.Z - distance);
        }
        return result;
    }
}
