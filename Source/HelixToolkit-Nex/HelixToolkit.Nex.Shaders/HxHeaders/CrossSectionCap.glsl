// Primitive id written for picking a cap: this value plus the plane index. Must match
// CrossSectionConfig.CapPrimitiveId in C#. The packed id is stored in a float target, so the value must
// not have all exponent bits set (NaN).
#define CROSS_SECTION_CAP_PRIMITIVE_ID 0x1FDFFCu

@code_gen
struct CrossSectionCapPushConstant {
    uint64_t fpConstAddress;
    uint planeIndex;
    uint materialId;

    vec3 center;        // World position on the plane.
    float halfSize;     // Half edge length of the quad.

    vec4 color;         // Alpha 0 = use the albedo of the material.

    vec3 hatchColor;
    float hatchSpacing; // Distance of the hatch lines in pixels. 0 = no hatching.

    uint nodeInfoIndex;
    uint hitable;
    float hatchWidth;   // Width of the hatch lines in pixels.
    uint _padding;
};
