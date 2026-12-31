# HelixToolkit.Nex.Shaders

The `HelixToolkit.Nex.Shaders` package is a comprehensive library for shader management and generation within the HelixToolkit-Nex 3D graphics engine. It provides tools and utilities for creating, compiling, and caching shaders, supporting advanced rendering techniques such as Forward Plus light culling, GPU-based frustum culling, and various post-processing effects.

## Overview

This package is integral to the HelixToolkit-Nex engine, facilitating the creation and management of shaders that are essential for rendering 3D graphics using the Vulkan API. It supports:
- Shader generation for various rendering techniques.
- Management of shader compilation and caching.
- Utilities for shader customization and optimization.

## Key Types

| Type                          | Description                                                                 |
|-------------------------------|-----------------------------------------------------------------------------|
| `BuildFlags`                  | Contains constants for shader build options, such as excluding mesh properties, enabling depth pre-pass, alpha masked rendering, and new options for transparent pass and Forward+ transparent light list. |
| `ForwardPlusLightCulling`     | Generates compute shaders for Forward+ light culling, now supporting separate opaque and transparent light lists. |
| `GpuFrustumCulling`           | Provides methods for generating compute shaders for GPU-based frustum culling, now includes support for multi-line and multi-point culling. |
| `GpuPointCompute`             | Generates the compute shader that runs custom code for every point of a point cloud. |
| `PointComputePC`              | Struct for push constants of the custom point compute shader.               |
| `Helpers`                     | Utility methods for creating and updating culling constants.                |
| `BloomMode`                   | Enum for selecting the active stage of the bloom shader.                    |
| `HighlightMode`               | Enum for selecting the active stage of the border-highlight shader.         |
| `PBRShadingMode`              | Enum for different PBR shading modes, now includes `CADFlat` for flat CAD-style shading. |
| `SampleTextureMode`           | Enum for texture sampling modes, including debug modes.                     |
| `SmaaMode`                    | Enum for selecting the active stage of the SMAA shader.                     |
| `ToneMappingMode`             | Enum for different tone mapping modes, with `Reinhard` now extended to support `maxWhiteLuminance`. |
| `ShaderBuilder`               | Processes shader source code and includes necessary headers.                |
| `ShaderCache`                 | Manages a cache of processed shader sources for efficient reuse.            |
| `ShaderCompiler`              | High-level API for building shaders with automatic header inclusion.        |
| `ShaderSources`               | Resolves the built-in GLSL files, from the embedded resources or from a source directory (`UseDirectory`). |
| `ShaderSourceWatcher`         | Collects the GLSL files that change in a source directory.                  |
| `ShaderDependencyTracker` / `IShaderReloadable` | Track the files used by the pipelines of an owner, and rebuild them when one changes. Used by shader hot reload, see the `HelixToolkit.Nex.Engine` README. |
| `ShaderReloadResult`          | Enum returned by `IShaderReloadable.ReloadShaders` and `ShaderDependencyTracker.Reload`: `Unaffected`, `Reloaded`, or `Failed`. On `Failed`, the previous pipelines remain in use. |
| `BillboardVertex`             | Struct for per-billboard input vertex data, now includes a `type` field for vertex type. |
| `BillboardDrawData`           | Struct for per-visible-billboard data written by the compute shader, now includes a `type` field for vertex type. |
| `BillboardDrawIndirectArgs`   | Struct for indirect draw arguments for DrawIndirect.                        |
| `BillboardExpandArgs`         | Struct for shared camera state for the billboard expansion compute shader, now includes additional padding for alignment. |
| `BillboardInfo`               | Struct containing information for each billboard, including `renderSpace` for size interpretation and `cullDistance` for distance culling. |
| `BillboardExpandPC`           | Struct for push constants for the billboard expansion compute shader.       |
| `BillboardRenderPC`           | Struct for push constants for the billboard render vertex/fragment shaders, now includes `billboardInfoAddress`. |
| `GpuNodeInfo`                 | Struct containing transformation and state information for nodes, used in culling. |
| `BBoxPushConstant`            | Struct for push constants for bounding box visualization.                   |
| `WireframePushConstants`      | Struct for push constants specific to wireframe rendering, including color and buffer addresses. |
| `SsaoPushConstants`           | Struct for push constants for the SSAO post-processing shader, newly added to support screen-space ambient occlusion. |
| `EnvironmentMapPushConstants` | Struct for push constants for the environment map shader, newly added to support HDR environment cubemap rendering. |
| `EnvironmentMapConstants`     | Struct containing parameters for environment map rendering, including cubemap index, intensity, blur, and rotation, plus a separate image-based-lighting source (`iblTexIndex`, `iblSamplerIndex`, `iblIntensity`, `iblRotationY`). |
| `AtmosphereConstants`         | Struct containing sky atmosphere parameters (scattering coefficients, scale heights, sun, unit scale), nested in `FPConstants`. |
| `ShadowConstants`             | Cascaded shadow map of one directional light (per-cascade light view-projections, splits, texel sizes, atlas/sampler indices, biases, soft-shadow filter radius and sample count, fade), nested in `FPConstants` as `shadow`. Sampled by `computeDirectionalShadow()` in `HxHeaders/ShadowSampling.glsl`. |
| `CullingConstants`            | Frustum culling view constants (`HxHeaders/FrustumCullingCommon.glsl`). `shadowCastersOnly` makes shadow views cull draws flagged `DRAW_TYPE_NO_SHADOW_CAST` (`HxHeaders/DrawTypeCheck.glsl`). |
| `SkyAtmospherePushConstants`  | Struct for push constants for the sky atmosphere background shader. |
| `SkyAtmosphereBakePushConstants` | Struct for push constants for the sky atmosphere cube-face bake shader (`Frag/psSkyAtmosphereBake.glsl`). |
| `GpuSkinning`                 | Generates the vertex deformation compute shaders (`Compute/SkinPalette.glsl`, `Compute/SkinVertices.glsl`: morph targets, then skinning). |
| `GpuJointInfluence`           | Struct with four joint indices and blend weights per vertex.                |
| `GpuMorphDelta` / `GpuMorphWeight` | Morph target displacement of a vertex (target-major), and an active (target, weight) pair. |
| `SkinPalettePC` / `SkinVertexPC` | Push constants for the skinning palette and vertex deformation passes.   |
| `GpuSkinning.FlagFlatNormals` / `GpuSkinning.FlagGeneratedTangents` | `SkinVertexPC.Flags` bits: flat normals with per-triangle consecutive vertices (face normals recomputed from the morphed triangles), and generated (not authored) tangents kept consistent with the morphed surface. |
| `GpuSkinning.FlagGeneratedTangentsUv1` | `SkinVertexPC.Flags` bit (use with `GpuSkinning.FlagGeneratedTangents`): the generated tangents are derived from the second texture coordinate set (TEXCOORD_1). |
| `BoneLine`                    | Struct describing a single bone for skeleton visualization in world space: `start`, `end`, and `color`. Generated from `Vert/vsBoneLine.glsl`. |
| `BoneLinePushConstant`        | Struct for push constants for the bone visualization vertex shader, including `bonesAddress`, `fpConstAddress`, `style` (0 = line, 1 = arrow, 2 = octahedral), and `headSize`. Generated from `Vert/vsBoneLine.glsl`. |
| `MorphLineMesh`               | Per-mesh data for the morph displacement visualization; each instance draws a line from a vertex's un-morphed position to its deformed position. Generated from `Vert/vsMorphLine.glsl`. |
| `MorphLinePushConstant`       | Struct for push constants for the morph displacement visualization vertex shader, including `meshAddress` and `fpConstAddress`. Generated from `Vert/vsMorphLine.glsl`. |
| `MeshDraw`                    | Mesh draw command; `skinnedVertexBufferAddress`/`skinnedVertexPropsBufferAddress` redirect vertex fetch to skinned output when non-zero. |
| `CrossSectionCapPushConstant` | Struct for push constants for the cross-section cap vertex and fragment shaders (`Vert/vsCrossSectionCap.glsl`, `Frag/psCrossSectionCap.glsl`): plane index, quad center and half size, cap color, hatch settings, and node info index. Generated from `HxHeaders/CrossSectionCap.glsl`. |

## Usage Examples

### Generating a Forward+ Light Culling Shader

```csharp
var config = ForwardPlusLightCulling.Config.Default;
string shaderSource = ForwardPlusLightCulling.GenerateComputeShader(config);
Console.WriteLine(shaderSource);
```

### Generating a Point Compute Shader

`GpuPointCompute.GenerateComputeShader` inserts your code into the body of `void computePoint(uint index, inout vec3 position, inout vec4 color)`. The helper functions `getPointCount()`, `getTime()`, `getDeltaTime()`, `getParameter(uint)`, `getSourcePosition(uint)`, and `getSourceColor(uint)` are available inside the code.

```csharp
string code = """
    position.y += sin(getTime() + float(index)) * getParameter(0u).x;
    """;
string shaderSource = GpuPointCompute.GenerateComputeShader(code);

// One work group per 64 points. Clouds larger than GpuPointCompute.MaxPointsPerDispatch
// need several dispatches with increasing PointComputePC.FirstPoint.
uint groupCount = GpuPointCompute.GetGroupSize(pointCount);
```

The point compute shader is built with `ShaderBuildOptions.UnescapeBraces = false`, so GLSL double braces in custom code are kept. Set this option to `false` when you build custom GLSL with `ShaderBuilder` yourself.

### Compiling a Shader with Custom Options

```csharp
var options = new ShaderBuildOptions
{
    StripComments = true,
    Defines = new Dictionary<string, string> { { "EXCLUDE_MESH_PROPS", "" }, { "DEPTH_PREPASS", "" }, { "ALPHA_MASK", "" }, { "TRANSPARENT_PASS", "" }, { "FP_USE_TRANSPARENT_LIGHT_LIST", "" } }
};

var compiler = new ShaderCompiler();
var result = compiler.CompileFragmentShader("shader source code here", options);

if (result.Success)
{
    Console.WriteLine("Shader compiled successfully.");
}
else
{
    Console.WriteLine("Shader compilation failed: " + string.Join("\n", result.Errors));
}
```

### Using the Shader Cache

```csharp
var cache = new ShaderCache(maxEntries: 100, expirationTime: TimeSpan.FromMinutes(10));
var cacheKey = ShaderCache.GenerateCacheKey("shader source", new ShaderBuildOptions(), ShaderStage.Fragment);

if (!cache.TryGet(cacheKey, out var entry))
{
    // Compile and cache the shader
    var compiler = new ShaderCompiler();
    var result = compiler.CompileFragmentShader("shader source code");
    if (result.Success)
    {
        cache.Set(cacheKey, result.Source, "source hash");
    }
}
```

`ShaderCache.Set` also accepts the GLSL files the shader was built from. The files are exposed through `ShaderCacheEntry.Dependencies`. They are not part of the cache key, so the cache must be cleared when one of them changes. `ShaderCompiler` records these dependencies automatically.

```csharp
cache.Set(cacheKey, result.Source, "source hash", dependencies: ["Frag/psBloom.glsl", "HxHeaders/HeaderFrag.glsl"]);

if (cache.TryGet(cacheKey, out var cached))
{
    Console.WriteLine(string.Join(", ", cached.Dependencies));
}
```

## Architecture Notes

- **Design Patterns**: The package utilizes the Builder pattern for shader compilation, allowing for a fluent API to configure shader build options.
- **Dependencies**: It relies on other HelixToolkit-Nex packages for ECS and rendering management.
- **Shader Management**: The package includes a robust caching mechanism to optimize shader compilation times and resource usage.
- **Shader Generation**: Provides utilities for generating GLSL shader code with support for various rendering techniques and optimizations.
- **Wireframe Rendering**: Introduces a new wireframe rendering mode with adaptive line thickness and anti-aliasing, controlled via `WireframePushConstants`.
- **SMAA Enhancements**: The SMAA shader now includes support for color-based edge detection and diagonal pattern detection, improving anti-aliasing quality.
- **SSAO Implementation**: A new SSAO (Screen-Space Ambient Occlusion) shader has been added, supporting multiple stages (occlusion, blur, composite) for enhanced ambient occlusion effects.
- **Environment Mapping**: Added support for HDR environment cubemap rendering with rotation and mip-level selection, integrated with PBR shading for consistent reflections.
- **Sky Atmosphere**: `HxHeaders/Atmosphere.glsl` provides a raymarched single-scattering atmosphere (Rayleigh, Mie, ozone; flat ground, km units) shared by `Frag/psSkyAtmosphere.glsl` (background) and the PBR template, which exposes `applyAtmosphere(vec4)` for aerial perspective and tints directional light 0 by the sunlight transmittance. `atmosphereSkyRadiance()` is shared by the background and `Frag/psSkyAtmosphereBake.glsl`, which bakes the sky into all six cube faces in one multiview draw (`gl_ViewIndex` selects the face) for image-based lighting. The PBR `environmentIBL()` samples `EnvironmentMapConstants.iblTexIndex` (environment cubemap or baked sky) with `iblIntensity` and `iblRotationY`.

## Compatibility

- **Target Framework**: Updated to .NET 10.0 to leverage the latest language features and performance improvements.
