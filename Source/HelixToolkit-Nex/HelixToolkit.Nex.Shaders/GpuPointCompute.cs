namespace HelixToolkit.Nex.Shaders;

/// <summary>
/// Compute shader that moves and recolors the points of a point cloud with custom GLSL code.
/// </summary>
public static class GpuPointCompute
{
    public const string ShaderPath = "Point/PointCompute.glsl";

    public const uint WorkGroupSize = 64;

    /// <summary>
    /// The number of points of one dispatch. Vulkan guarantees 65535 work groups. Larger clouds need
    /// several dispatches with increasing <see cref="PointComputePC.FirstPoint"/>.
    /// </summary>
    public const uint MaxPointsPerDispatch = 65535 * WorkGroupSize;

    private const string CodeMarker = "/*TEMPLATE_POINT_COMPUTE_CODE*/";
    private const string AdditionalCodeMarker = "/*TEMPLATE_POINT_COMPUTE_ADDITIONAL_CODE*/";

    public static uint GetGroupSize(uint pointCount)
    {
        return (pointCount + WorkGroupSize - 1) / WorkGroupSize;
    }

    /// <summary>
    /// Inserts custom code into the shader.
    /// </summary>
    /// <param name="code">
    /// The body of <c>void computePoint(uint index, inout vec3 position, inout vec4 color)</c>.
    /// </param>
    /// <param name="additionalCode">Functions and constants used by <paramref name="code"/>.</param>
    public static string GenerateComputeShader(string code, string? additionalCode = null)
    {
        var shader = GlslUtils
            .GetEmbeddedGlslShader(ShaderPath)
            .Replace(AdditionalCodeMarker, additionalCode)
            .Replace(CodeMarker, code);
        var options = new ShaderBuildOptions { UnescapeBraces = false };
        var result = new ShaderBuilder(ShaderStage.Compute, options).Build(shader);
        if (!result.Success)
        {
            throw new InvalidOperationException(
                "Failed to build point compute shader: " + string.Join("\n", result.Errors)
            );
        }
        return result.Source!;
    }
}
