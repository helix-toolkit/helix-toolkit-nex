using HelixToolkit.Nex.Graphics.Vulkan;

namespace HelixToolkit.Nex.Material.Tests;

/// <summary>
/// Compiles the generated material shaders to SPIR-V on a headless Vulkan device.
/// </summary>
[TestClass]
[TestCategory("GPURequired")]
public sealed class PBRMaterialShaderCompilationTests
{
    private static IContext? _context;

    [ClassInitialize]
    public static void ClassInitialize(TestContext _)
    {
        _context = VulkanBuilder.CreateHeadless(
            new VulkanContextConfig { TerminateOnValidationError = true }
        );
    }

    [ClassCleanup]
    public static void ClassCleanup()
    {
        _context?.Dispose();
        _context = null;
    }

    private static void AssertCompiles(PBRMaterialShaderBuilder builder)
    {
        using var result = builder.BuildMaterialPipeline(_context!, "Test");
        Assert.IsTrue(result.Success, string.Join("\n", result.Errors));
        Assert.IsTrue(result.VertexShader.Valid);
        Assert.IsTrue(result.FragmentShader.Valid);
    }

    [TestMethod]
    [DataRow]
    [DataRow(BuildFlags.OUTPUT_DRAW_ID)]
    [DataRow(BuildFlags.OUTPUT_DRAW_ID, BuildFlags.ALPHA_MASK)]
    [DataRow(BuildFlags.OUTPUT_DRAW_ID, BuildFlags.FP_USE_TRANSPARENT_LIGHT_LIST)]
    [DataRow(BuildFlags.OUTPUT_DRAW_ID, BuildFlags.TRANSPARENT_PASS)]
    public void UberShader_Compiles(params string[] defines)
    {
        var builder = new PBRMaterialShaderBuilder().WithForwardPlus(true);
        foreach (var define in defines)
        {
            builder.WithDefine(define);
        }
        AssertCompiles(builder);
    }

    [TestMethod]
    public void EveryMaterialType_CompilesOnItsOwn()
    {
        foreach (var registration in PBRMaterialTypeRegistry.GetAllRegistrations())
        {
            AssertCompiles(
                new PBRMaterialShaderBuilder()
                    .WithForwardPlus(true)
                    .WithMaterialType(registration.Name)
            );
        }
    }

    [TestMethod]
    public void CustomCodeAndMain_Compile()
    {
        AssertCompiles(
            new PBRMaterialShaderBuilder()
                .WithForwardPlus(true)
                .WithCustomCode("vec4 customColor() { return vec4(1.0, 0.0, 0.0, 1.0); }")
                .WithCustomMain("void main() { outColor = customColor(); }")
        );
    }

    [TestMethod]
    [DataRow(8u, 64u)]
    [DataRow(16u, 128u)]
    [DataRow(32u, 255u)]
    public void LightCullingShader_Compiles(uint tileSize, uint maxLights)
    {
        var source = ForwardPlusLightCulling.GenerateComputeShader(
            new ForwardPlusLightCulling.Config { TileSize = tileSize, MaxLightsPerTile = maxLights }
        );
        using var module = _context!.CreateShaderModuleGlsl(source, ShaderStage.Compute, "Cull");
        Assert.IsTrue(module.Valid);
    }

    [TestMethod]
    public void BuildAndCompileShader_ReturnsModule()
    {
        var (result, module) = _context!
            .BuildAndCompileShader()
            .WithStage(ShaderStage.Fragment)
            .WithDefine("VALUE", "0.5")
            .WithSource("layout(location = 0) out vec4 c; void main() { c = vec4(VALUE); }")
            .WithDebugName("Test")
            .Build();
        using (module)
        {
            Assert.IsTrue(result.Success, string.Join("\n", result.Errors));
            Assert.IsTrue(module.Valid);
        }
    }
}
