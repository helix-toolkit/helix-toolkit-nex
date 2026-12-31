# HelixToolkit.Nex.Material

The `HelixToolkit.Nex.Material` package provides a comprehensive framework for managing materials in the HelixToolkit-Nex 3D graphics engine. It supports the creation, management, and rendering of Physically Based Rendering (PBR) materials, custom material buffers, point materials, billboard materials, and line materials, integrating seamlessly with the Vulkan API through the HelixToolkit-Nex engine.

## Overview

The `HelixToolkit.Nex.Material` package is responsible for:
- Managing PBR materials and their properties.
- Supporting custom material buffers for advanced shading techniques.
- Handling point materials for point cloud rendering.
- Managing billboard materials for efficient billboard rendering.
- Managing line materials for line rendering.
- Integrating with the HelixToolkit-Nex ECS and Render Graph systems.

This package plays a crucial role in the rendering pipeline, providing the necessary abstractions and implementations to handle various material types and their associated shaders.

## Key Types

| Type | Description |
|------|-------------|
| `PBRMaterial` | Base class for all materials used in rendering. |
| `CustomBufferPBRMaterial<T>` | Extends `PBRMaterial` to support custom buffers. |
| `CustomMaterialBuffer<T>` | Manages GPU-side storage buffers for custom material properties. |
| `ICustomMaterialBuffer` | Interface for managing custom material buffers. |
| `IPBRMaterialManager` | Interface for managing PBR materials and their pipelines. |
| `IShaderReloadable` | Interface for managers that rebuild their render pipelines when shader files change. Implemented by the PBR, point, line, and billboard material managers, and by `PointComputeManager`. |
| `PBRMaterialManager` | Implements `IPBRMaterialManager` for managing PBR materials. |
| `PBRMaterialProperties` | Manages PBR material properties for a single material instance. |
| `PBRTextureSlot` | Flags enum selecting which PBR texture slots are sampled with the second UV set (`TEXCOORD_1`). |
| `PBRMaterialShaderBuilder` | Builds shader code for materials with GLSL integration. |
| `PBRMaterialTypeRegistry` | Global registry for material types and their shader implementations. |
| `PointMaterialManager` | Manages point cloud render pipelines. |
| `PointMaterialRegistry` | Registry for point material types and their shader implementations. |
| `PointComputeShader` | Custom GLSL code that moves and recolors the points of a point cloud. |
| `IPointComputeManager` / `PointComputeManager` | Compiles and caches the compute pipelines of `PointComputeShader`s. |
| `BillboardMaterialManager` | Manages billboard render pipelines. |
| `BillboardMaterialRegistry` | Registry for billboard material types and their shader implementations. |
| `LineMaterialManager` | Manages line render pipelines. |
| `LineMaterialRegistry` | Registry for line material types and their shader implementations. |
| `MaterialTypeId` | Represents a unique identifier for material types. |
| `MaterialPropertyCreator` | Facilitates creation and configuration of material properties. |
| `GraphicsSettings` | Provides static render settings including formats and frame configurations. |
| `ColorAttachment` | Represents the configuration for color blending in render pipelines. |
| `MaterialPassType` | Enum representing different material pass types, including `AlphaMask` and `Wireframe`. |

## Usage Examples

### Creating a Custom PBR Material

```csharp
// Define a custom struct matching the GLSL layout
[StructLayout(LayoutKind.Sequential)]
public struct CustomProps
{
    public Vector4 Color;
    public float Intensity;
}

// Create a custom buffer for the material
var customBuffer = new CustomMaterialBuffer<CustomProps>(context, "CustomMaterial");

// Set properties
customBuffer.Properties = new CustomProps { Color = new Vector4(1, 0, 0, 1), Intensity = 0.5f };

// Update buffer and use in rendering
customBuffer.Update();
MeshDrawPushConstant.customMaterialBufferAddress = customBuffer.GpuAddress;
```

### Managing PBR Materials

```csharp
var materialManager = new PBRMaterialManager(context, propertyManager);

// Create a new PBR material
var materialCreator = materialManager.CreateMaterial("MyMaterial", name => new PBRMaterial(name));

// Retrieve and modify material properties
var materialProperties = materialCreator.Create();
materialProperties.Albedo = new Color4(1, 0, 0, 1);
materialProperties.Metallic = 0.5f;
materialProperties.BumpScale = 1.0f;
materialProperties.DisplaceScale = 0.5f;
```

### Creating the Material Property Manager with an Event Channel

`PBRMaterialPropertyManager` takes an optional `EventChannel`. When no channel is supplied, the manager creates its own through `EventBus.CreateChannel`. Pass an existing channel, such as the engine's, to publish `MaterialPropsUpdatedEvent` on it.

```csharp
// The manager creates its own channel and exposes it through Events
var propertyManager = new PBRMaterialPropertyManager();

// Or publish material property events on a channel shared with the engine
var sharedPropertyManager = new PBRMaterialPropertyManager(Engine.Events);

// The channel that the manager publishes to
EventChannel channel = sharedPropertyManager.Events;
```

### Selecting the Second UV Set for Texture Slots

`PBRMaterialProperties.SecondUvSlots` selects which texture slots are sampled with the second UV set (`TEXCOORD_1`). Slots that are not included use the first UV set (`TEXCOORD_0`).

```csharp
var materialProperties = materialCreator.Create();

// Sample the albedo and normal maps with TEXCOORD_1; all other slots use TEXCOORD_0
materialProperties.SecondUvSlots = PBRTextureSlot.Albedo | PBRTextureSlot.Normal;

// Read back the current selection
PBRTextureSlot slots = materialProperties.SecondUvSlots;
```

### Managing Billboard Materials

```csharp
var billboardManager = new BillboardMaterialManager(context, shaderRepository);

// Create pipelines for all registered billboard materials
int createdPipelines = billboardManager.CreatePipelinesFromRegistry();

// Retrieve a pipeline handle for a specific material type
var pipelineHandle = billboardManager.GetPipeline(new MaterialTypeId(1)); // Example ID
```

### Managing Line Materials

```csharp
var lineManager = new LineMaterialManager(context, shaderRepository);

// Create pipelines for all registered line materials
int createdPipelines = lineManager.CreatePipelinesFromRegistry();

// Retrieve a pipeline handle for a specific line material type
var pipelineHandle = lineManager.GetPipeline(new MaterialTypeId(1)); // Example ID
```

### Registering a New Line Material Type

```csharp
var blendConfig = new ColorAttachment
{
    BlendEnabled = true,
    RgbBlendOp = BlendOp.Add,
    AlphaBlendOp = BlendOp.Add,
    SrcRGBBlendFactor = BlendFactor.One,
    SrcAlphaBlendFactor = BlendFactor.One,
    DstRGBBlendFactor = BlendFactor.OneMinusSrcAlpha,
    DstAlphaBlendFactor = BlendFactor.OneMinusSrcAlpha,
};

var typeId = LineMaterialRegistry.Register(
    "CustomLine",
    """
    vec4 color = getLineColor();
    return color;
    """,
    blendConfig: blendConfig
);
```

### Using AlphaMask Material Pass

```csharp
var alphaMaskMaterial = new PBRMaterial("AlphaMaskMaterial");
var alphaMaskPipeline = materialManager.GetMaterialPipeline(alphaMaskMaterial.MaterialId, MaterialPassType.AlphaMask);

// Bind and render with alpha mask pipeline
commandBuffer.BindRenderPipeline(alphaMaskPipeline);
// ... issue draw calls
```

### Reloading Shaders

The PBR, point, line, and billboard material managers implement `IShaderReloadable`. When shader files change, call `ReloadShaders` with the set of changed files. Each manager rebuilds the pipelines that depend on those files and returns a `ShaderReloadResult`. The manager disposes the previous pipelines after it replaces them. Calling `ReloadShaders` on a disposed manager throws `ObjectDisposedException`.

```csharp
// PBRMaterialManager exposes ReloadShaders directly
ShaderReloadResult pbrResult = materialManager.ReloadShaders(changedFiles);

// The point, line, and billboard managers are typed as their interfaces,
// so access the reload contract through IShaderReloadable
if (billboardManager is IShaderReloadable reloadableBillboards)
{
    ShaderReloadResult billboardResult = reloadableBillboards.ReloadShaders(changedFiles);
}
```

### Overriding Pipeline Reload in a Custom PBR Material

`PBRMaterial.OnReloadPipelines` is a `protected virtual` method that the manager calls, instead of `OnCreate`, when it rebuilds pipelines after a shader change. The default implementation builds the same pipelines as `OnCreate` and does not call `OnCreate`. Override `OnReloadPipelines` when `OnCreate` modifies the pipeline descriptions.

```csharp
public class MyPBRMaterial : PBRMaterial
{
    public MyPBRMaterial(string name) : base(name) { }

    protected override bool OnReloadPipelines(
        IContext context,
        IList<RenderPipelineDesc> pipelineDescSets
    )
    {
        // Apply the same description changes that OnCreate makes, then rebuild
        return base.OnReloadPipelines(context, pipelineDescSets);
    }
}
```

## Architecture Notes

- **Design Patterns**: The package utilizes the Factory and Singleton patterns for material creation and management.
- **Dependencies**: Relies on `HelixToolkit.Nex.Graphics` for rendering context and pipeline management, and `HelixToolkit.Nex.Shaders` for shader compilation and management.
- **Events**: `IPBRMaterialPropertyManager.Events` is the channel for `MaterialPropsUpdatedEvent`, usually the channel of the engine (`Engine.Events`) instead of `EventBus.Instance`. Custom managers must implement it, and one that wraps another manager must return the channel of the wrapped manager.
- **Integration**: Works with the HelixToolkit-Nex ECS and Render Graph systems to ensure efficient material management and rendering.

The `HelixToolkit.Nex.Material` package is a vital component of the HelixToolkit-Nex engine, providing robust and flexible material management capabilities essential for advanced 3D rendering applications.
