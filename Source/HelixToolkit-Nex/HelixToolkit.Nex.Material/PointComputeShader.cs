namespace HelixToolkit.Nex.Material;

/// <summary>
/// Custom GLSL code that moves and recolors the points of a point cloud on the GPU. It is compiled when it
/// is used first. Share one instance between all point clouds that use the same code.
/// </summary>
/// <remarks>
/// The code can use these functions:
/// <list type="bullet">
/// <item><c>uint getPointCount()</c></item>
/// <item><c>float getTime()</c>: seconds since the first frame of the engine</item>
/// <item><c>float getDeltaTime()</c>: seconds since the previous frame of the world</item>
/// <item><c>vec4 getParameter(uint i)</c>: one of the 4 parameters of the <c>PointCompute</c></item>
/// <item><c>vec3 getSourcePosition(uint i)</c> and <c>vec4 getSourceColor(uint i)</c>: the original data of
/// any point</item>
/// </list>
/// </remarks>
public sealed class PointComputeShader
{
    /// <summary>
    /// Gets the name used in log messages.
    /// </summary>
    public string Name { get; }

    /// <summary>
    /// Gets the body of <c>void computePoint(uint index, inout vec3 position, inout vec4 color)</c>.
    /// </summary>
    public string Code { get; }

    /// <summary>
    /// Gets the functions and constants used by <see cref="Code"/>.
    /// </summary>
    public string? AdditionalCode { get; }

    /// <param name="name">The name used in log messages.</param>
    /// <param name="code">
    /// The body of <c>void computePoint(uint index, inout vec3 position, inout vec4 color)</c>. It runs for
    /// every point. <c>position</c> (in the local space of the node) and <c>color</c> start with the original
    /// values of the point, not with the result of the previous frame. The color is multiplied by the color
    /// of the node.
    /// </param>
    /// <param name="additionalCode">Functions and constants used by <paramref name="code"/>.</param>
    public PointComputeShader(string name, string code, string? additionalCode = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        Name = name;
        Code = code;
        AdditionalCode = additionalCode;
    }
}
