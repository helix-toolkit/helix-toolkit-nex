#include "HxHeaders/HeaderVertex.glsl"
#include "HxHeaders/VertStruct.glsl"
#include "HxHeaders/Utils.glsl"
#include "HxHeaders/ForwardPlusConstants.glsl"
#include "HxHeaders/MeshDraw.glsl"
#include "HxHeaders/MeshInfo.glsl"
#include "HxHeaders/Instancing.glsl"
#include "HxHeaders/HeaderPackEntity.glsl"
#include "HxHeaders/PBRProperties.glsl"
#include "HxHeaders/NodeInfo.glsl"
#include "HxHeaders/DrawTypeCheck.glsl"
#include "HxHeaders/ClipPlanes.glsl"

layout(location = 0) out vec3 fragWorldPos;
layout(location = 1) out flat uint materialId;
layout(location = 2) out vec4 fragColor;

#ifdef WIREFRAME_PASS
#else
#ifndef EXCLUDE_MESH_PROPS
layout(location = 3) out vec3 fragNormal;
layout(location = 4) out vec4 fragTangent;
layout(location = 5) out vec2 fragTexCoord;
layout(location = 7) out vec2 fragTexCoord1;
#endif
#endif

#ifdef OUTPUT_DRAW_ID
layout(location = 6) out flat uvec2 fragEntityId;
#endif


invariant gl_Position;

layout(push_constant) uniform Pc {
    MeshDrawPushConstant value;
} pc;

layout(buffer_reference, std430, buffer_reference_align = 16) readonly buffer VertexBuffer {
    vec4 value[];
};

layout(buffer_reference, std430, buffer_reference_align = 16) readonly buffer VertexPropsBuffer {
    GpuVertexProps value[];
};

layout(buffer_reference, std430, buffer_reference_align = 16) readonly buffer VertexColorBuffer {
    vec4 colors[];
};

layout(buffer_reference, std430, buffer_reference_align = 16) readonly buffer FPBuffer {
    FPConstants fpConstants;
};

layout(buffer_reference, std430, buffer_reference_align = 16) readonly buffer InstancingBuffer {
    InstanceTransform instancing[];
};

layout(buffer_reference, std430, buffer_reference_align = 4) readonly buffer InstancingIndexBuffer {
    uint value[];
};

layout(buffer_reference, std430, buffer_reference_align = 16) readonly buffer MeshDrawBuffer {
    MeshDraw draws[];
};

layout(buffer_reference, std430, buffer_reference_align = 16) readonly buffer MeshInfoBuffer {
    MeshInfo value[];
};

layout(buffer_reference, std430, buffer_reference_align = 16) readonly buffer MaterialBuffer {
    PBRProperties materials[];
};

layout(buffer_reference, std430, buffer_reference_align = 16) readonly buffer NodeInfoBuffer {
    GpuNodeInfo value[];
};

FPConstants fpConst = FPBuffer(pc.value.fpConstAddress).fpConstants;

uint meshDrawIndex = gl_DrawID + pc.value.drawCommandIdxOffset;

MeshDraw meshDraw = MeshDrawBuffer(pc.value.meshDrawBufferAddress).draws[meshDrawIndex];

MeshInfo meshInfo = MeshInfoBuffer(fpConst.meshInfoBufferAddress).value[meshDraw.meshId];

GpuNodeInfo nodeInfo = NodeInfoBuffer(fpConst.nodeInfoBufferAddress).value[meshDraw.nodeInfoIndex];

void getDisplaceTex(uint materialId, out uint dispTex, out uint dispSampler, out float dispScale, out float dispBase) {
    if (fpConst.materialBufferAddress == 0) {
        dispTex = 0;
        dispSampler = 0;
        dispScale = 1.0;
        dispBase = 0.5;
        return;
    }
    MaterialBuffer materialBuf = MaterialBuffer(fpConst.materialBufferAddress);
    dispTex = materialBuf.materials[materialId].displaceTexIndex;
    dispSampler = materialBuf.materials[materialId].displaceSamplerIndex;
    dispScale = materialBuf.materials[materialId].displaceScale;
    dispBase = materialBuf.materials[materialId].displaceBase;
}

uint getInstancingIndex() {
    if (meshDraw.instancingBufferAddress == 0) {
        return 0;
    }
    if (meshDraw.cullable != 0 && meshDraw.instancingIndexBufferAddress != 0) {
        InstancingIndexBuffer instancingIdx = InstancingIndexBuffer(meshDraw.instancingIndexBufferAddress);
        return instancingIdx.value[gl_InstanceIndex];
    }
    return gl_InstanceIndex;
}

InstanceTransform instIdentity = InstanceTransform(vec4(0.0, 0.0, 0.0, 1.0), vec3(0.0), 1.0);
InstanceTransform getInstancingMatrix(uint index) {
    if (meshDraw.instancingBufferAddress == 0) {
        return instIdentity;
    }
    InstancingBuffer instancingBuf = InstancingBuffer(meshDraw.instancingBufferAddress);
    return instancingBuf.instancing[index];
}

GpuVertexProps emptyProps;

// Skinned meshes read the vertices written by the skinning compute pass instead of the bind pose.
uint64_t vertexBufferAddress = meshDraw.skinnedVertexBufferAddress != 0
    ? meshDraw.skinnedVertexBufferAddress
    : meshInfo.vertexBufferAddress;

uint64_t vertexPropsBufferAddress = meshDraw.skinnedVertexPropsBufferAddress != 0
    ? meshDraw.skinnedVertexPropsBufferAddress
    : meshInfo.vertexPropsBufferAddress;

vec4 getVertex() {
    if (vertexBufferAddress == 0) {
        return vec4(0.0);
    }
    VertexBuffer vertexBuf = VertexBuffer(vertexBufferAddress);
    return vec4(vertexBuf.value[gl_VertexIndex].xyz, 1);
}

GpuVertexProps getVertexProps() {
    if (vertexPropsBufferAddress == 0) {
        return emptyProps;
    }
    VertexPropsBuffer propsBuf = VertexPropsBuffer(vertexPropsBufferAddress);
    return propsBuf.value[gl_VertexIndex];
}

vec4 getVertexColor() {
    if (meshInfo.vertexColorBufferAddress == 0) {
        return vec4(1.0);
    }
    VertexColorBuffer colorBuf = VertexColorBuffer(meshInfo.vertexColorBufferAddress);
    return colorBuf.colors[gl_VertexIndex];
}

// Template function to calculate vertex output
void calVertexOutput(in uint index, out vec4 pos, out vec3 wp, out vec3 normal, out vec4 tangent, out vec4 color, out vec2 texCoord) {
/*TEMPLATE_CALCULATE_VERTEX_OUTPUT_IMPL_START*/
    vec4 position = getVertex();
    uint displaceTex = 0; 
    uint displaceSampler = 0;
    float displaceScale = 1.0;
    float displaceBase = 0.5;
    getDisplaceTex(meshDraw.materialId, displaceTex, displaceSampler, displaceScale, displaceBase);
    GpuVertexProps vertProps = getVertexProps();
    if (displaceTex != 0 && displaceSampler != 0 && displaceScale != 0) {        
        float h = textureBindless2D(displaceTex, displaceSampler, vertProps.texCoord).r - displaceBase;
        position.xyz += vertProps.normal * h * displaceScale;
    }

    InstanceTransform instance = getInstancingMatrix(index);

    vec4 worldPos = nodeInfo.transform * position;
    worldPos = vec4(transformCoordQuaternion(worldPos.xyz, instance.quaternion, instance.scale, instance.translation), 1);

    wp = worldPos.xyz;
    pos = fpConst.viewProjection * worldPos;
#ifndef EXCLUDE_MESH_PROPS
    normal = normalMatrix(mat3(nodeInfo.transform)) * vertProps.normal;
    normal = normalize(rotateQuaternion(normal, instance.quaternion));
    vec3 tangentXYZ = mat3(nodeInfo.transform) * vertProps.tangent.xyz;
    tangentXYZ = normalize(rotateQuaternion(tangentXYZ, instance.quaternion));
    tangent = vec4(tangentXYZ, vertProps.tangent.w);

    texCoord = vertProps.texCoord;
#endif
    color = getVertexColor();
/*TEMPLATE_CALCULATE_VERTEX_OUTPUT_IMPL_END*/
}

void main() {
    materialId = meshDraw.materialId;
#ifdef EXCLUDE_MESH_PROPS
    vec3 fragNormal;
    vec4 fragTangent;
    vec2 fragTexCoord;
#endif
    uint idx = getInstancingIndex();
    calVertexOutput(idx, gl_Position, fragWorldPos, fragNormal, fragTangent, fragColor, fragTexCoord);
    writeClipDistances(
        fpConst.clipPlanes,
        fpConst.clipPlaneCount,
        fragWorldPos,
        isClipped(meshDraw.drawType) ? pc.value.clipDisableMask : CLIP_DISABLE_ALL
    );
#ifndef WIREFRAME_PASS
#ifndef EXCLUDE_MESH_PROPS
    fragTexCoord1 = getVertexProps().texCoord1;
#endif
#endif

#ifdef OUTPUT_DRAW_ID
    fragEntityId = packObjectInfo(nodeInfo.worldId, nodeInfo.entityId, idx) * uint(isHitable(meshDraw.drawType));
#endif
}

