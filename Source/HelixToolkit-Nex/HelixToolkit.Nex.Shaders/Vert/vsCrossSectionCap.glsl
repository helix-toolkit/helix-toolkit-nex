#include "HxHeaders/HeaderVertex.glsl"
#include "HxHeaders/ForwardPlusConstants.glsl"
#include "HxHeaders/ClipPlanes.glsl"
#include "HxHeaders/CrossSectionCap.glsl"

layout(push_constant) uniform Pc {
    CrossSectionCapPushConstant value;
} pc;

layout(buffer_reference, std430, buffer_reference_align = 16) readonly buffer FPBuffer {
    FPConstants value;
};

FPConstants fpConst = FPBuffer(pc.value.fpConstAddress).value;

// A quad in the clip plane, drawn as a triangle strip
void main() {
    vec3 n = fpConst.clipPlanes[pc.value.planeIndex].xyz;
    vec3 u = normalize(cross(n, abs(n.x) < 0.5 ? vec3(1.0, 0.0, 0.0) : vec3(0.0, 1.0, 0.0)));
    vec3 v = cross(n, u);
    vec2 corner = vec2(gl_VertexIndex & 1, gl_VertexIndex >> 1) * 2.0 - 1.0;
    vec3 worldPos = pc.value.center + (u * corner.x + v * corner.y) * pc.value.halfSize;

    gl_Position = fpConst.viewProjection * vec4(worldPos, 1.0);
    // The other planes trim the cap
    writeClipDistances(fpConst.clipPlanes, fpConst.clipPlaneCount, worldPos, 1u << pc.value.planeIndex);
}
