#include "HxHeaders/HeaderCompute.glsl"
#include "Point/PointStructs.glsl"

layout(local_size_x = 64, local_size_y = 1, local_size_z = 1) in;

layout(buffer_reference, std430, buffer_reference_align = 16) readonly buffer SourceBuffer {
    vec4 value[];
};

layout(buffer_reference, std430, buffer_reference_align = 16) writeonly buffer OutputBuffer {
    vec4 value[];
};

layout(push_constant) uniform PC {
    PointComputePC value;
} pc;

// ------------------------------------------------------------------
// FUNCTIONS FOR CUSTOM CODE
// ------------------------------------------------------------------

/// Number of points of the cloud.
uint getPointCount() {
    return pc.value.pointCount;
}

/// Seconds since the first frame of the engine. The same for all viewports of a frame.
float getTime() {
    return pc.value.time;
}

/// Seconds since the previous frame of the world.
float getDeltaTime() {
    return pc.value.deltaTime;
}

/// PointCompute.Parameter0 to Parameter3.
vec4 getParameter(uint i) {
    switch (i) {
        case 0u: return pc.value.parameter0;
        case 1u: return pc.value.parameter1;
        case 2u: return pc.value.parameter2;
        case 3u: return pc.value.parameter3;
        default: return vec4(0.0);
    }
}

/// Original position of any point (i < getPointCount()) in the local space of the node.
vec3 getSourcePosition(uint i) {
    return SourceBuffer(pc.value.srcVertexAddress).value[i].xyz;
}

/// Original color of any point (i < getPointCount()). White if the geometry has no colors.
vec4 getSourceColor(uint i) {
    return pc.value.srcColorAddress != 0
        ? SourceBuffer(pc.value.srcColorAddress).value[i]
        : vec4(1.0);
}

/*TEMPLATE_POINT_COMPUTE_ADDITIONAL_CODE*/

void computePoint(uint index, inout vec3 position, inout vec4 color) {
/*TEMPLATE_POINT_COMPUTE_CODE*/
}

void main() {
    // Large clouds are split into several dispatches
    uint index = pc.value.firstPoint + gl_GlobalInvocationID.x;
    if (index >= pc.value.pointCount) {
        return;
    }
    vec3 position = getSourcePosition(index);
    vec4 color = getSourceColor(index);
    computePoint(index, position, color);
    OutputBuffer(pc.value.dstVertexAddress).value[index] = vec4(position, 1.0);
    OutputBuffer(pc.value.dstColorAddress).value[index] = color;
}
