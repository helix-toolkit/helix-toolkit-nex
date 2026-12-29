#include "HxHeaders/HeaderFrag.glsl"
#include "HxHeaders/ForwardPlusConstants.glsl"
#include "HxHeaders/NodeInfo.glsl"
#include "HxHeaders/PBRProperties.glsl"
#include "HxHeaders/HeaderPackEntity.glsl"
#include "HxHeaders/CrossSectionCap.glsl"

layout(location = 0) out vec4 outColor;
layout(location = 1) out vec2 idOut;

layout(push_constant) uniform Pc {
    CrossSectionCapPushConstant value;
} pc;

layout(buffer_reference, std430, buffer_reference_align = 16) readonly buffer FPBuffer {
    FPConstants value;
};

layout(buffer_reference, std430, buffer_reference_align = 16) readonly buffer NodeInfoBuffer {
    GpuNodeInfo value[];
};

layout(buffer_reference, std430, buffer_reference_align = 16) readonly buffer MaterialBuffer {
    PBRProperties materials[];
};

void main() {
    FPBuffer fp = FPBuffer(pc.value.fpConstAddress);

    vec3 color = pc.value.color.rgb;
    if (pc.value.color.a == 0.0 && fp.value.materialBufferAddress != 0) {
        color = MaterialBuffer(fp.value.materialBufferAddress).materials[pc.value.materialId].albedo;
    }
    float dpiScale = max(fp.value.dpiScale, 1.0);
    float spacing = pc.value.hatchSpacing * dpiScale;
    // Lines at 45 degrees, so their distance is measured along the diagonal
    if (spacing > 0.0 && mod((gl_FragCoord.x + gl_FragCoord.y) * 0.70710678, spacing) < pc.value.hatchWidth * dpiScale) {
        color = pc.value.hatchColor;
    }
    // The light grid does not exist yet in this pass. Shade as if lit from the camera.
    vec3 toCamera = normalize(fp.value.inverseView[2].xyz);
    float facing = abs(dot(fp.value.clipPlanes[pc.value.planeIndex].xyz, toCamera));
    outColor = vec4(color * mix(0.5, 1.0, facing), 1.0);

    GpuNodeInfo node = NodeInfoBuffer(fp.value.nodeInfoBufferAddress).value[pc.value.nodeInfoIndex];
    uvec2 id = packObjectInfo(node.worldId, node.entityId, 0u) * pc.value.hitable;
    idOut = packPrimitiveId(id, CROSS_SECTION_CAP_PRIMITIVE_ID + pc.value.planeIndex);
}
