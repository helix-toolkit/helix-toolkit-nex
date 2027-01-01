# HelixToolkit.Nex.Rendering

HelixToolkit.Nex.Rendering is a comprehensive rendering package designed for the HelixToolkit-Nex 3D graphics engine. It provides a robust set of tools and components for rendering 3D scenes using the Vulkan API, leveraging advanced techniques such as Forward Plus lighting, GPU-based culling, and post-processing effects.

## Overview

HelixToolkit.Nex.Rendering is responsible for managing the rendering pipeline of the HelixToolkit-Nex engine. It integrates with the engine's Entity Component System (ECS) to render 3D scenes efficiently. Key features include:
- **Forward Plus Lighting**: Efficiently handles a large number of lights using tiled light culling.
- **GPU-Based Culling**: Performs frustum and instance culling on the GPU to reduce CPU load.
- **Post-Processing Effects**: Supports a variety of post-processing effects such as Bloom, FXAA, and Tone Mapping.
- **Render Graph**: Manages the execution order of rendering nodes to optimize performance and resource usage.

## Key Types

| Type                             | Description                                                                 |
|----------------------------------|-----------------------------------------------------------------------------|
| `IIndexable`                     | Interface for components that can be indexed.                               |
| `MeshDrawInfo`                   | Represents a mesh render component with geometry and material associations. |
| `PointDrawInfo`                  | Describes a point cloud attached to an entity.                              |
| `BillboardDrawInfo`              | Describes one or more billboards attached to an entity.                     |
| `LineDrawInfo`                   | Describes line geometry attached to an entity.                              |
| `ForwardPlusLightCullingNode`    | Performs tiled Forward+ light culling.                                      |
| `FrustumCullNode`                | Executes GPU-based frustum culling, including line and point culling.       |
| `GpuCuller`                      | GPU frustum culling of mesh/line/point draw streams against a `CullView`; shared by `FrustumCullNode` and `ShadowMapNode`. |
| `CullView`                       | A view (camera or light) that `GpuCuller` culls against: matrices, frustum, distance/screen-size limits, shadow-caster filtering. |
| `CrossSectionCapNode`            | Fills the cuts of the cross section planes with stencil-counted caps, after `DepthPassNode`. |
| `CrossSectionConfig`             | Per-`RenderContext` clip planes, cap color and hatching (`RenderContext.CrossSection`). |
| `ShadowMapNode`                  | Renders the cascaded shadow map of one directional light (GPU-culled per cascade) in `RenderStage.Prepare`. |
| `ShadowMapConfig`                | Per-`RenderContext` cascaded shadow settings (`RenderContext.ShadowMap`) and the cascades fitted each frame. |
| `CascadedShadowMaps`             | Fits stabilized orthographic, reverse-Z cascades (`ShadowCascade`) to a camera and light direction. |
| `IDirectionalLightData`          | Directional light data with a CPU copy of the uploaded lights (`IRenderDataProvider.DirectionalLights`). |
| `DrawTypeFlags`                  | Per-draw flags in the upper bits of `MeshDraw.DrawType` (e.g. `NoShadowCast`); not stream variants. |
| `BillboardCullNode`              | Performs culling operations on billboards based on screen size and distance.|
| `RenderContext`                  | Manages rendering state and resources for a frame.                          |
| `RenderGraph`                    | Organizes and executes rendering nodes in a defined order.                  |
| `PostEffect`                     | Base class for post-processing effects.                                     |
| `Renderer`                       | Manages the lifecycle and execution of render nodes.                        |
| `RenderParams`                   | Contains render parameters including background color and other settings.   |
| `BoundingBoxPostEffect`          | Renders wireframe bounding boxes for debugging purposes.                    |
| `SkeletonPostEffect`             | Draws the bones of skinned meshes as lines, arrows or octahedra (`BoneStyle`), optionally without depth test. |
| `SkeletonPostEffect.SkeletonOverlay` | Marks a skinned mesh entity for bone visualization and sets the bone color. |
| `MorphPostEffect`                | Draws the morph target displacement of each vertex of morphed meshes as a line (un-morphed to morphed position, skinned when the mesh is skinned); `LengthScale`, `MinLength`, `UseDepthTest`. |
| `MorphPostEffect.MorphOverlay`   | Marks a morphed mesh entity for displacement visualization and sets the line color. |
| `BoneStyle`                      | Enumerates the shapes used to draw bones: `Line`, `Arrow`, and `Octahedral`. |
| `WireframePostEffect`            | Renders wireframe overlays on meshes with customizable color and depth bias.|
| `BorderHighlightPostEffect`      | Renders colored outlines around mesh silhouettes.                           |
| `RenderGraphResourceAllocationException` | Exception thrown when a render-graph resource fails to allocate. |
| `PickingContext`                 | Manages GPU-based picking operations by reading entity information from a texture.|
| `IInstancingManager`             | Interface for managing instancing resources, including lifecycle and GPU uploads.|
| `InstancingManager`              | Manages a pool of `Instancing` objects, providing lifecycle and GPU resource management.|
| `SMAANode`                       | Performs Subpixel Morphological Anti-Aliasing (SMAA) with configurable quality and debug modes. |
| `FXAANode`                       | Performs Fast Approximate Anti-Aliasing (FXAA) with configurable quality settings. |
| `BillboardHelper`                | Provides factory helpers for creating image/icon billboards.                |
| `GizmoManager`                   | Manages gizmo instances, including creation, binding, and manipulation.     |
| `SysEncodingKind`                | Enumerates alternate encodings for system-specific rendering.               |
| `SsaoMath`                       | Provides GPU-free reference implementations for SSAO effect math.           |
| `EnvironmentMapConfig`           | Configures environment-map (skybox) rendering for a render context.         |
| `EnvironmentMapNode`             | Renders an HDR environment cubemap as the scene background (skybox).        |
| `SkyAtmosphereConfig`            | Configures the dynamic sky atmosphere (scattering media, sun, units) for a render context. |
| `SkyAtmosphereNode`              | Renders a raymarched sky atmosphere as the scene background in place of the environment map. |
| `SkyAtmosphereIblNode`           | Bakes the sky atmosphere into a mipmapped cubemap each frame for PBR image-based lighting. |
| `RenderSpace`                    | Specifies the space in which a draw primitive's size/thickness is measured. |
| `LineCap`                        | Shape of unconnected line segment ends: `Butt`, `Square`, `Round`.          |
| `LineJoin`                       | How connected line segments are joined: `None`, `Miter`, `Bevel`, `Round`.  |
| `Skeleton`                       | Shared skinning asset holding the inverse bind matrices of a joint hierarchy. |
| `Skinning`                       | Binds a skinned mesh to its joint entities and owns the compute skinning buffers. |
| `Morphing`                       | Binds a mesh with morph targets to its `MorphWeights` and owns the weight buffer (and the output buffers when the mesh is not skinned). |
| `SkinningNode`                   | Deforms all skinned and morphed meshes on the GPU (palette + vertex compute passes; morph targets, then skinning) in `RenderStage.Prepare`. |
| `ISkinningData`                  | Provides the per-frame deformation dispatches (`SkinningDispatch`) to `SkinningNode`. |
| `PointCompute`                   | Moves and recolors the points of a point cloud with a `PointComputeShader` and owns the output buffers. |
| `PointComputeNode`               | Runs the compute shaders of all point clouds in `RenderStage.Prepare`.      |
| `IPointComputeData`              | Provides the work of the current viewport (`PointComputeDispatch`) to `PointComputeNode`. |
| `SkinningDispatch`               | Record struct pairing a `Skinning` and/or `Morphing` with its bind-pose `Geometry` for one deformation dispatch. |

## Recent Changes

### New Features

- **Compute shaders for point clouds**: `PointDrawInfo.Compute` moves and recolors points on the GPU. See [Animating a Point Cloud on the GPU](#animating-a-point-cloud-on-the-gpu). `IRenderDataProvider.PointComputeData` and `IResourceManager.PointComputeManager` are new optional members that return `null` by default.
- **Frame identity (breaking)**: `RenderContext.Frame` (`FrameInfo`) identifies the displayed frame while the render graph runs. `IRenderDataProvider` gained `FrameId` and `DeltaTime`, and `Update()` became `Update(in FrameInfo frame)`. Compare `FrameId` to run work once per frame when several viewports render the same world. Custom implementations must add these members.
- **Cross sections**: `CrossSectionCapNode` (`EngineBuilder.WithCrossSection()`) and `RenderContext.CrossSection` cut the scene with up to 4 planes per viewport. Only opaque closed meshes are filled. While a plane is active, back-face culling is off for all opaque meshes, including those with `MeshDrawInfo.Clippable = false`.
- **Stencil on demand (breaking)**: nodes and post effects return `true` from `RequiresStencil` to get a depth buffer with a stencil aspect. `IResourceManager.RenderTargetFormats` (new member) and `Renderer.RenderTargetFormats` hold the formats of the engine. Pipelines that draw into the scene depth buffer must use its `DepthFormat`, not `GraphicsSettings.DepthBufferFormat`. `GizmoSolidHandlePipeline.Create` and `GizmoRenderNodeResilience.TrySetup` take the depth format.
- **Gizmo drags (behavior change)**: `TransformManipulator` moves, rotates and scales targets that are already rotated or scaled along the axis of the handle. In `GizmoSpace.Local`, the handles are now drawn along the axes of the target (`GizmoDrawInfo.Orientation`), which the drags already used. Custom `IGizmoManipulator`s must not compose `delta * target`: the delta uses the world axes, so apply its linear part after the rotation and scale of the target, and add its translation.
- **Skipped viewports (breaking)**: `RenderContext.BeginFrame` returns `bool`. If `IRenderDataProvider.Update` returns `false`, `Renderer.Render` records nothing for the viewport, where it only logged a warning before. The same applies to `IResourceManager.Update`. Custom implementations must return `false` only if nothing can be drawn. Picking requests of a skipped viewport, including one that is too small to render, are dropped without calling back.
- **Exceptions while recording**: `Renderer.Render` and `Engine.RenderOffscreen` discard the command buffer, including one passed in, before the exception leaves them. Do not submit it afterwards. Picking requests recorded into a command buffer that is not submitted are dropped without calling back.

- **Resource events**: `IInstancingManager.Events` and `IResourceManager.Events` expose the channel for the resource events of an engine, which replaces `EventBus.Instance` for them. `IResourceManager.ProcessEvents` dispatches the queued events; the engine calls it every frame. Custom implementations must add these members.

- **Several viewports per submit**: the per-render constant rings (`PrepareNode` frame constants, `GpuCuller` view constants of `FrustumCullNode` and `ShadowMapNode`, `ShadowMapNode` cascade constants, `ForwardPlusLightCullingNode` constants) and the dynamic instancing, skinning and morph rings now reuse a slot only after the submits reading it complete (see `RingFixSizeBuffer<T>` in HelixToolkit.Nex.Graphics). Recording several `RenderContext`s into one command buffer, as the ImGui editor sample does, no longer overwrites a viewport's camera, cull or cascade constants before the GPU reads them. `GpuCuller`'s `maxViewsPerFrame` now only sizes the ring up front.

- **Cascaded shadow maps**: `ShadowMapNode` (`EngineBuilder.WithShadowMap()`) renders shadows of one directional light (`ShadowMapConfig.LightIndex`, default 0) into a `Z_F32` atlas (`SystemBufferNames.TextureShadowMap`): up to 4 cascades side by side, each `TileResolution` texels square (`Resolution`, reduced so the atlas stays within `MaxAtlasWidth` = 16384 and the device's `IContext.GetMaxImageDimension2D()`). The node runs in `RenderStage.Prepare` after `PrepareNode` and `SkinningNode` and before `FrustumCullNode`; for each cascade it GPU-culls the opaque mesh streams against the light frustum (keeping only shadow casters) and draws them depth-only. `PrepareNode` fits the cascades (bounding spheres of the camera frustum slices, snapped to whole texels so edges do not shimmer) and packs them into `FPConstants.shadow` (`ShadowConstants`); the PBR shaders attenuate that light by `computeDirectionalShadow()` (`HxHeaders/ShadowSampling.glsl`) with a depth-comparison sampler, normal-offset bias, a soft-shadow filter (`Softness` world-space radius, `FilterSamples` taps on a per-pixel rotated Vogel disk, each tap corrected for the receiver plane's light-space slope so wide kernels do not self-shadow) and a fade toward `MaxDistance`. Configure per viewport via `RenderContext.ShadowMap`; `MeshDrawInfo.CastShadow` opts meshes out of casting. Alpha-masked, transparent, line and point geometry does not cast shadows yet.
- **GpuCuller / CullView**: Frustum culling was extracted from `FrustumCullNode` into `GpuCuller` so several views can be culled per frame. Culling writes visibility in place into the draw buffers, so a view must be culled and drawn before the next view is culled; each `SetView` uses its own constant-buffer slot. `CullingConstants` gained `shadowCastersOnly`.
- **IDirectionalLightData**: `IRenderDataProvider.DirectionalLights` now returns `IDirectionalLightData`, which adds `Lights` (the CPU copy of the uploaded `DirectionalLights`).
- **Sky atmosphere**: `SkyAtmosphereConfig` (`RenderContext.SkyAtmosphere`) and `SkyAtmosphereNode` add a dynamic, raymarched sky: Rayleigh, Mie and ozone single scattering over a flat ground with world +Y as up, lengths in kilometers and world units converted via `KmPerUnit` (default 0.001, one unit = one meter). While enabled, the node draws the background in place of `EnvironmentMapNode` (which skips itself), the PBR, Flat and Unlit shading models apply aerial perspective (distance haze) through `applyAtmosphere()`, and directional light 0 is used as the sun and tinted by the sunlight transmittance (`SunFromDirectionalLight`); its intensity also drives the sky's sun intensity, scaled by `DirectionalLightIntensityScale` (`SunIntensityFromDirectionalLight`), and its colour tints the sky and haze (`SunColorFromDirectionalLight`; otherwise `SunColor`). `ShowEnvironmentMapAsSpace` draws the environment cubemap behind the atmosphere (e.g. a star field). Below the horizon the background fades from the horizon sky into `GroundColor` (lit by the horizon radiance) over `GroundBlendAngle`. With `ImageBasedLighting` (default on), `SkyAtmosphereIblNode` bakes the sky (without the sun disc, seen from the fixed ground altitude) into `SystemBufferNames.TextureSkyAtmosphereCube` (64² per face, full mip chain) in a single multiview pass, and the PBR image-based lighting samples it instead of the environment cubemap, scaled by `ImageBasedLightingIntensity`. It re-bakes every frame by default; `ImageBasedLightingUpdateInterval` limits the rate per render context (a bake is still forced on the first frame and on any config change, while directional-light changes wait for the next interval, so keep the default in render-on-demand apps). The CAD and debug shading models, and point/line/billboard materials, are not hazed.
- **Line caps and joins**: `LineDrawInfo` gained `Cap` (`LineCap`, default `Butt`), `Join` (`LineJoin`, default `Miter`) and `MiterLimit` (default 4, SVG `stroke-miterlimit` semantics). Line geometry stays a list of disjoint 2-vertex segments; the line shader treats consecutive segments as connected when the end vertex of one equals the start vertex of the next (and the last segment with the first, for closed loops). Connected segments are split along the joint's angle bisector, so translucent lines no longer overlap or leave gaps at corners. Edge anti-aliasing and the cap/join shape are applied in the line fragment template's `main()` for every line material, so custom `OutputColorImplementation` code no longer needs to feather the edge. Set `Join = LineJoin.None` to render every segment independently.
- **LineDrawInfo defaults**: Added an explicit parameterless constructor so `new LineDrawInfo { ... }` applies the documented property defaults (`LineColor = White`, `LineThickness = 1`, `Join = Miter`, …) instead of zero-initializing the struct.
- **RenderSpace**: Introduced to specify the space in which a draw primitive's size/thickness is measured, replacing the `FixedSize` boolean with a more descriptive enum.
- **BillboardHelper**: Updated to use `RenderSpace` instead of `FixedSize` for determining the size interpretation of billboards.
- **LineDrawInfo**: Added `RenderSpace` property to determine how line thickness is interpreted.
- **PointDrawInfo**: Added `RenderSpace` property to determine how point size is interpreted.
- **EnvironmentMapConfig**: Added to configure environment-map (skybox) rendering per `RenderContext`.
- **EnvironmentMapNode**: Added to render an HDR environment cubemap as the scene background.
- **BillboardHelper**: Added to provide factory helpers for creating image/icon billboards.
- **GizmoManager Enhancements**: Added binding and drag manipulation capabilities for gizmo instances.
- **GizmoManager.Binding**: Introduced to manage runtime target-binding for gizmo instances.
- **GizmoManager.Drag**: Added drag-manipulation lifecycle for gizmos, including begin, update, and end drag operations.
- **GizmoManager.Factory**: Enhanced to support gizmo creation, updating, and removal with caching for handle sets.
- **BillboardCullNode**: Added to perform culling operations on billboards based on screen size and distance.
- **DrawStream Enhancements**: Introduced `DrawStreamType` and `DrawStreamVariants` for more precise control over draw stream characteristics.
- **RenderGraphResourceAllocationException**: Added to handle resource allocation failures in the render graph.
- **Material Type Name Properties**: Updated `LineDrawInfo` and `PointDrawInfo` to use `LineMaterialTypeName` and `PointMaterialTypeName` respectively for material lookup.
- **PickingContext**: Enhanced to use `GetBufferData` for reading results, improving resource management.
- **Barrier Presets**: Introduced `BarrierPreset` for more precise control over buffer synchronization.
- **InstancingManager**: Added to manage instancing resources, including lifecycle, eventing, GPU-upload, and deferred-removal.
- **Instancing**: Updated to support dynamic and static instancing modes with ring buffers to prevent GPU stalls.
- **SysEncodingKind**: Added to enumerate alternate encodings for system-specific rendering.
- **SsaoMath**: Added to provide GPU-free reference implementations of SSAO effect math, including parameter validation and depth/normal reconstruction.
- **LineDrawInfo / PointDrawInfo Textures**: `Texture` (`TextureRef`) and `Sampler` (`SamplerRef`) configure the bindless texture and sampler, matching `BillboardDrawInfo`. They replace the former `TextureIndex` and `SamplerIndex` properties.
- **SkeletonPostEffect**: Added to visualize skeleton bones of skinned meshes as lines, arrows, or octahedra. Bones are drawn on top of the scene by default; `UseDepthTest`, `Style` (`BoneStyle`), and `HeadSize` control depth testing and bone shape.

### Removed Features

- **PointCloudDrawInfo**: Removed and replaced by `PointDrawInfo`.
- **PointCullNode**: Removed and its functionality integrated into `FrustumCullNode`.

### Updated Sampler Handling

- **SamplerRef**: Replaced `SamplerResource` with `SamplerRef` for improved resource management and validation.
- **Validation**: Added validation checks for sampler creation to ensure resources are correctly initialized.

### FrustumCullNode

- **Buffer Management**: Updated to include `BufferMeshInfo` as an input and output dependency for better resource tracking and management.
- **Render Setup**: Added `OnSetupRender` method to manage buffer dependencies.
- **Camera Frustum**: Now uses `CameraFrustum` from `RenderContext` for culling operations.

### ForwardPlusLightCullingNode

- **Render Setup**: Added `OnSetupRender` method to manage texture dependencies.
- **Light Count Limiting**: Added logic to cap the number of lights processed to prevent out-of-range indices.

### MeshDrawInfo

- **Variants Property**: Renamed from `Category` to `Variants` to determine the draw stream category based on instancing, hitability, and dynamic state.
- **CastShadow**: New (default `true`, also for `default(MeshDrawInfo)`). Not a stream variant: it sets `DrawTypeFlags.NoShadowCast` in `DrawTypeBits`, which the mesh draw stream writes to `MeshDraw.DrawType`.

### Draw Stream Enhancements

- **DrawStreamType and DrawStreamVariants**: Introduced to replace `DrawStreamCategory` for more precise control over draw stream characteristics.
- **IDrawStream**: Updated `GetMaterialTypes` method for zero-allocation material type enumeration.
- **IDrawStreamRegistry**: Added `GetStreamsCore` method for zero-allocation stream enumeration.
- **`IStaticMeshIndexData.LayoutVersion`**: Changes whenever the shared static index buffer is packed again. Anything that cached a `Geometry.IndexOffset` must read it again then.
- **MeshDrawStreamEnumerable**: Introduced for efficient enumeration of draw streams without heap allocations.

### CameraParams

- **Equality and Identity**: Added `Equals` and `IsIdentity` methods for `CameraParams` to facilitate comparison and identity checks.

### BorderHighlightPostEffect

- **Optimization**: Improved grouping logic for color passes to minimize the number of passes required.

### WireframePostEffect

- **Optimization**: Simplified entity retrieval logic for wireframe draws.

### EnvironmentMapConfig

- **Master Switch Scope**: `Enabled` now also turns off PBR cubemap reflections. `ShouldRenderCubeMap` returns `true` only when `Enabled` and `RenderCubeMap` are both set and a valid cubemap texture is assigned. `RenderCubeMap` no longer operates independently of `Enabled`.

### EnvironmentMapNode

- **Global Wireframe**: The node is skipped when `RenderParams.EnableGlobalWireframe` is enabled, because the depth pre-pass does not run in that mode and the background would otherwise be drawn over the wireframe lines.
- **Sky Atmosphere**: The node is skipped while `RenderContext.SkyAtmosphere.Enabled` is set; `SkyAtmosphereNode` draws the background instead. The cubemap still drives PBR image-based lighting unless the sky's `ImageBasedLighting` is on, in which case the baked sky cube is used.

## Usage Examples

### Setting Up a Render Graph

```csharp
var services = new ServiceCollection();
var renderGraph = new RenderGraph(services.BuildServiceProvider());

renderGraph
    .AddTexture("MainColor", p => p.Context.Context.CreateTexture2D(...))
    .AddPass(
        "DepthPass",
        inputs: [new RenderResource("MainColor", ResourceType.Texture)],
        outputs: [new RenderResource("DepthBuffer", ResourceType.Texture)],
        onSetup: res => { /* Setup code here */ }
    );
```

### Adding a Mesh Component

```csharp
var meshDrawInfo = new MeshDrawInfo(
    geometry: myGeometry,
    materialProperties: myMaterialProperties,
    instancing: myInstancing
);
```

### Adding a Skinned Mesh

Bone skinning runs in a compute pass ahead of rendering. The geometry must carry per-vertex
`JointInfluences` (four joints and weights per vertex); the joints are regular scene nodes whose
`WorldTransform` drives each bone.

```csharp
var skeleton = new Skeleton(inverseBindMatrices);             // shared, one matrix per joint
var skinning = new Skinning(skeleton, jointNodes.Select(n => n.Entity).ToArray());
var meshDrawInfo = new MeshDrawInfo(
    geometry: skinnedGeometry,                                // geometry.JointInfluences populated
    materialProperties: myMaterialProperties,
    skinning: skinning
);
```

- `SkinningNode` computes `palette[j] = jointMatrix[j] * inverseBind[j]` and then skins positions,
  normals and tangents (linear blend skinning) into buffers owned by the `Skinning`. Mesh draw
  commands reference those buffers (`MeshDraw.skinnedVertexBufferAddress`), so every pass
  (depth, opaque, transparent, picking, wireframe) reads the skinned vertices without re-skinning.
- Joint matrices are uploaded relative to the mesh node, so the mesh node's own transform does not
  affect the pose (glTF semantics).
- Skinned meshes are never frustum culled (`MeshDrawInfo.IsCullable` is `false`) because their
  bind-pose bounds do not cover the animated pose.
- A `Skinning` holds the output of one geometry and must not be shared between mesh entities.
  Instanced skinned meshes share one pose across all instances.
- `Skinning` and `Skeleton` own GPU buffers and must be disposed by their owner.
- Each frame, skinned meshes are exposed to the render graph through `IRenderDataProvider.SkinningData`,
  an `ISkinningData` whose `Dispatches` supply one `SkinningDispatch` per skinned mesh. It is `null`
  when no skinning data provider is registered.

### Adding a Mesh with Morph Targets

Morph targets run in the same compute pass as skinning, before it (glTF order). The geometry carries
the targets (`Geometry.MorphTargets`); the weights are a `MorphWeights` that animation channels or
your code change at runtime.

```csharp
var weights = new MorphWeights([0f, 0.5f]);                   // one weight per morph target
var meshDrawInfo = new MeshDrawInfo(
    geometry: morphGeometry,                                  // geometry.MorphTargets populated
    materialProperties: myMaterialProperties,
    morphing: new Morphing(weights)
);
weights[0] = 1f;                                              // re-uploaded on the next frame
```

- Only the non-zero weights are uploaded, and only when `MorphWeights.Version` changes, so meshes
  with many targets cost one pass over their active targets per vertex.
- The deformed output belongs to the `Skinning` when the mesh is also skinned, otherwise to the
  `Morphing`. `MeshDrawInfo.DeformedVertexBuffer` returns the buffer the draws read.
- Morphed meshes are never frustum culled (`MeshDrawInfo.IsCullable` is `false`).
- A `Morphing` must not be shared between mesh entities; share the `MorphWeights` instead (as the
  primitives of a glTF mesh do). `Morphing` owns GPU buffers and must be disposed by its owner.
- `Morphing.MorphPosition` applies the uploaded weights on the CPU; picking uses it so pick positions
  match the morphed (and skinned) triangle.

### Animating a Point Cloud on the GPU

```csharp
var shader = new PointComputeShader(
    "Wave",
    """
        float dist = length(position.xz);
        position.y += sin(dist * 2.0 - getTime() * 3.0) * getParameter(0).x;
        color.rgb *= 0.5 + 0.5 * position.y;
    """
);
var compute = new PointCompute(shader) { Parameter0 = new Vector4(1.5f, 0, 0, 0) };
pointCloudNode.Compute = compute; // Dispose it when it is no longer used, before the context
```

The code is the body of `void computePoint(uint index, inout vec3 position, inout vec4 color)`. It can call
`getPointCount()`, `getTime()`, `getDeltaTime()`, `getParameter(i)`, `getSourcePosition(i)` and
`getSourceColor(i)`. Pass functions of your own as `additionalCode`.

- Every frame starts with the original points of the geometry, in the local space of the node. The number of
  points does not change.
- The shader runs once per displayed frame. All viewports show the same points, so it cannot depend on the
  camera.
- Point clouds that share a `PointCompute` must have the same geometry. Others draw their original points.
  Do not share one between worlds with different geometries: it works, but recreates the buffers for every viewport.
- If the shader does not compile, the error is logged and the original points are drawn.
- The CPU does not know the new positions. These point clouds are never culled, their bounds stay those of
  the original points, and `PickingResult.WorldPosition` is the original position of the picked point.
  `PickingResult.InstanceId` is correct.
- Custom pipelines must include `PointComputeNode`. The original points are drawn if it is missing or
  disabled, or if there is not enough GPU memory for the results.

### Adding a Billboard Component

```csharp
var billboardDrawInfo = new BillboardDrawInfo
{
    BillboardGeometry = new BillboardGeometry(),
    Color = new Color4(1f, 1f, 1f, 1f),
    RenderSpace = RenderSpace.World,
    CullDistance = 100f // Set culling distance
};
```

### Creating an Image Billboard

```csharp
var texture = new TextureRef(...);
var sampler = new SamplerRef(...);
var billboard = BillboardHelper.CreateImageBillboard(
    texture,
    sampler,
    width: 100f,
    height: 100f,
    tint: new Color4(1f, 1f, 1f, 1f),
    renderSpace: RenderSpace.Screen
);
```

### Applying Post-Processing Effects

```csharp
var postEffectsNode = new PostEffectsNode();
postEffectsNode.AddEffect(new Bloom { Threshold = 0.8f, Intensity = 2.0f });
postEffectsNode.AddEffect(new Fxaa { Quality = FxaaQuality.Medium });
```

### Visualizing Bounding Boxes

```csharp
var boundingBoxEffect = new BoundingBoxPostEffect
{
    UseDepthTest = true
};
boundingBoxEffect.Apply(renderResources, ref readSlot, ref writeSlot);
```

### Highlighting Mesh Borders

```csharp
var borderHighlightEffect = new BorderHighlightPostEffect();
borderHighlightEffect.Apply(renderResources, ref readSlot, ref writeSlot);
```

### Visualizing Skeletons

`SkeletonPostEffect` draws one line segment per joint, from the joint's parent to the joint, for every
skinned mesh entity that carries a `SkeletonPostEffect.SkeletonOverlay` component. Attach the overlay
to the skinned mesh entity with your ECS world's component-add API.

```csharp
var skeletonEffect = new SkeletonPostEffect
{
    Style = BoneStyle.Octahedral, // BoneStyle.Line, BoneStyle.Arrow (default), or BoneStyle.Octahedral
    HeadSize = 0.15f,             // Fraction of bone length in [0, 1]; defaults to 0.2
    UseDepthTest = false          // Default: bones are drawn on top of the scene
};

// Mark the skinned mesh entity for visualization with a custom color
// (SkeletonOverlay.Default is a yellow overlay):
var overlay = new SkeletonPostEffect.SkeletonOverlay(new Color4(0f, 1f, 0f, 1f));
```

### Configuring Environment Map

```csharp
var environmentMapConfig = new EnvironmentMapConfig
{
    Texture = myCubemapTexture,
    Intensity = 1.5f,
    RotationY = MathF.PI / 4,
    Blur = 0.5f
};
renderContext.EnvironmentMap = environmentMapConfig;
```

### Configuring Sky Atmosphere

Requires `SkyAtmosphereNode` in the pipeline (`EngineBuilder.WithSkyAtmosphere()`).

```csharp
var sky = renderContext.SkyAtmosphere;
sky.Enabled = true;
sky.KmPerUnit = 0.001f;              // one world unit = one meter (default)
sky.SunFromDirectionalLight = true;  // sun follows directional light 0 (default)
sky.SunIntensityFromDirectionalLight = true; // sky brightness follows light 0 (default)
sky.DirectionalLightIntensityScale = 25f;     // light intensity 0.8 -> sun intensity 20
sky.SunColorFromDirectionalLight = true;     // sky tint follows light 0's colour (default)
sky.GroundColor = new Vector3(0.3f, 0.28f, 0.25f); // ground tint below the horizon
sky.ImageBasedLighting = true;       // bake the sky for PBR ambient light and reflections (default)
sky.ImageBasedLightingUpdateInterval = TimeSpan.FromMilliseconds(100); // optional: re-bake at most 10x/s
sky.AerialPerspectiveScale = 50f;    // exaggerate the haze for a small scene
// Optional: draw the environment cubemap behind the atmosphere as a star field.
sky.ShowEnvironmentMapAsSpace = true;
```

Custom PBR material types can haze their output by returning `applyAtmosphere(color)` from
their `OutputColorImplementation`.

### Configuring Shadows

Requires `ShadowMapNode` in the pipeline (`EngineBuilder.WithShadowMap()`). Shadows are enabled by
default once the node is present and directional light `LightIndex` exists.

```csharp
var shadows = renderContext.ShadowMap;
shadows.LightIndex = 0;        // directional light casting the shadow
shadows.CascadeCount = 3;      // 1..4; changing it (or Resolution) reallocates the atlas
shadows.Resolution = 2048;     // texels per cascade (64..8192); TileResolution is what is used,
                               // reduced so all cascades fit side by side in MaxAtlasWidth (16384)
                               // and the device's 2D image limit
shadows.MaxDistance = 100f;    // view distance covered by the cascades (clamped to the far plane)
shadows.CasterExtrusion = 0f;  // 0 = MaxDistance: how far toward the light casters are captured
shadows.DepthBias = 1f;        // caster constant bias (depth-buffer units)
shadows.SlopeScaledDepthBias = 2f;
shadows.NormalBias = 1.5f;     // receiver offset in texels of its cascade
shadows.Softness = 0.05f;      // soft-shadow radius in world units (0 = hard shadows)
shadows.FilterSamples = 16;    // filter taps on a per-pixel rotated disk (1..64)

meshNode.CastShadow = false;   // still receives shadows
```

Soft-shadow cost scales with `FilterSamples` and barely with `Softness` (taps are issued four at a
time so their fetch latency overlaps). Measured GPU frame time at 1920x1080 with the ground filling the
view on a GeForce GTX 1050 Ti Max-Q, relative to hard shadows: 8 taps +1.3 ms, 16 taps +1.4 to 2.0 ms,
32 taps +3.7 ms, 64 taps +7.9 ms (`ShadowMapRenderingTests.Benchmark_ShadowFilterCost_1080p`).

## Architecture Notes

- **Entity Component System (ECS)**: The rendering engine uses an ECS architecture to manage entities and their components, allowing for flexible and efficient scene management.
- **Render Graph**: The render graph organizes rendering tasks into nodes, ensuring that resources are used efficiently and that tasks are executed in the correct order.
- **Reverse-Z**: The engine uses a reverse-Z depth buffer to improve precision in depth testing.
- **Shared visibility**: GPU culling writes visibility in place into each draw stream's buffer, so the streams hold one view's visibility at a time. Passes that cull for another view (`ShadowMapNode`) must cull and draw that view before `FrustumCullNode` culls for the camera, which is enforced by the `BufferShadowCullPlaceholder` graph edge. If the camera cull is disabled, `ShadowMapNode` restores pass-through visibility.
- **Post-Processing**: Post-processing effects are modular and can be added or removed easily, allowing for customizable rendering pipelines.

HelixToolkit.Nex.Rendering is designed to be both powerful and flexible, providing developers with the tools they need to create high-performance 3D applications.
