/// Per-visible-point data written by the compute shader and read by the vertex shader.
@code_gen
struct PointDraw {
    uint vertexCount;     // Always 4 (triangle strip quad)
    uint instanceCount;   // Rendered Point_Quad instance count = pointCount (one centered quad per single-vertex point) when rendered, 0 when culled/node-disabled (written by PointFrustumCull; NOT a 0/1 flag, NOT a vertex count).
    uint firstVertex;     // Always 0
    uint firstInstance;   // Always 0 (carries no point index; point index s is surfaced via gl_InstanceIndex, not firstInstance).

    uint meshId; // Unique geometry id, used for fetching bounding box.
    uint pointColor; // The point color.
    uint materialType; // The material type, used for shader permutation.
    uint pointCount; // point count.

    uint cullable; // Whether this mesh is cullable, used for frustum culling.
    uint nodeInfoIndex;
    uint entityId; // The entity id this mesh belongs to, used for GPU picking.
    float pointSize; // Point Size

    uint drawType; // Draw type
    uint textureId;
    uint samplerId;
    uint renderSpace; // 0 = Screen (fixed pixel diameter), 1 = World (world-space diameter, distance-scaled)

    uint64_t computedVertexBufferAddress; // Positions written by PointCompute. 0 = use the geometry.
    uint64_t computedColorBufferAddress; // Colors written by PointCompute. Only used with computed positions.
};

/// Push constants of the custom point compute shader. At most 128 bytes, which every device supports.
@code_gen
struct PointComputePC {
    vec4 parameter0;
    vec4 parameter1;
    vec4 parameter2;
    vec4 parameter3;
    uint64_t srcVertexAddress; // Original positions (vec4[]).
    uint64_t srcColorAddress;  // Original colors (vec4[]), 0 if the geometry has none.
    uint64_t dstVertexAddress; // Resulting positions (vec4[]).
    uint64_t dstColorAddress;  // Resulting colors (vec4[]).
    uint firstPoint;           // First point of this dispatch.
    uint pointCount;           // Number of points of the whole cloud.
    float time;                // Seconds since the first frame.
    float deltaTime;           // Seconds since the previous frame.
};

/// Push constants for the point render vertex/fragment shaders.
@code_gen
struct PointRenderPC {
    uint64_t fpConstAddress;         // GPU address of FPConstants buffer.
    uint64_t meshDrawBufferAddress;  // GPU address of the PointDraw buffer.
    uint     drawCommandIdxOffset;   // Offset added to gl_DrawID to index the PointDraw buffer.
    uint     _padding0;              // Padding for 8-byte alignment.
};
