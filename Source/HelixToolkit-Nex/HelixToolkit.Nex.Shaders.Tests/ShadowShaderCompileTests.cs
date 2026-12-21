using HelixToolkit.Nex.Graphics;
using HelixToolkit.Nex.Graphics.Vulkan;
using HelixToolkit.Nex.Material;

namespace HelixToolkit.Nex.Shaders.Tests;

/// <summary>
/// Compiles the shaders touched by cascaded shadow mapping: the frustum culling compute shaders
/// (shadow-caster filtering) and the PBR fragment shader (shadow sampling).
/// </summary>
[TestClass]
[TestCategory("GPURequired")]
[TestCategory("Integration")]
public class ShadowShaderCompileTests
{
    private static IContext? _context;

    [ClassInitialize]
    public static void ClassInit(TestContext context)
    {
        var config = new VulkanContextConfig
        {
            TerminateOnValidationError = true,
            EnableValidation = false,
        };
        _context = VulkanBuilder.CreateHeadless(config);
    }

    [ClassCleanup]
    public static void ClassCleanup()
    {
        _context?.Dispose();
    }

    [TestMethod]
    [DataRow(GpuFrustumCulling.CullMode.MultiMeshSingleInstance)]
    [DataRow(GpuFrustumCulling.CullMode.SingleMeshInstancing)]
    [DataRow(GpuFrustumCulling.CullMode.ResetInstanceCount)]
    [DataRow(GpuFrustumCulling.CullMode.MultiLineSingleInstance)]
    [DataRow(GpuFrustumCulling.CullMode.MultiPointSingleInstance)]
    public void FrustumCullingComputeShader_CompilesAndCreatesPipeline(GpuFrustumCulling.CullMode mode)
    {
        var source = GpuFrustumCulling.GenerateComputeShader(mode);
        using var module = _context!.CreateShaderModuleGlsl(source, ShaderStage.Compute, $"Cull{mode}");
        Assert.IsTrue(module.Valid, "Shader module should be valid");
        using var pipeline = _context!.CreateComputePipeline(
            new ComputePipelineDesc { ComputeShader = module }
        );
        Assert.IsTrue(pipeline.Valid, "Compute pipeline should be valid");
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("TRANSPARENT_PASS")]
    [DataRow("ALPHA_MASK")]
    [DataRow("EXCLUDE_MESH_PROPS")]
    public void PbrFragmentShader_WithShadowSampling_Compiles(string? define)
    {
        var builder = new PBRMaterialShaderBuilder().WithMaterialType(1u);
        if (define is not null)
        {
            builder.WithDefine(define);
        }
        using var result = builder.BuildMaterialPipeline(_context!, $"ShadowPbr_{define ?? "Opaque"}");

        Assert.IsTrue(result.Success, string.Join("\n", result.Errors));
        Assert.IsTrue(result.FragmentShader.Valid, "Fragment shader should be valid");
    }

    [TestMethod]
    public void ShadowCompareSampler_CanBeCreated()
    {
        using var sampler = _context!.CreateSampler(
            new SamplerStateDesc
            {
                MinFilter = SamplerFilter.Linear,
                MagFilter = SamplerFilter.Linear,
                WrapU = SamplerWrap.Clamp,
                WrapV = SamplerWrap.Clamp,
                WrapW = SamplerWrap.Clamp,
                DepthCompareEnabled = true,
                DepthCompareOp = CompareOp.GreaterEqual,
                DebugName = "TestShadowCompare",
            }
        );
        Assert.IsTrue(sampler.Valid);
    }
}
