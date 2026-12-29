// Clips geometry by the cross-section planes. Include it in vertex shaders only.
// The length must match CLIP_PLANE_COUNT in ForwardPlusConstants.glsl.
// Invariant, so the depth pre-pass and the shading passes cut at the same place.
invariant out float gl_ClipDistance[4];

// Set in disableMask: the plane with that index does not clip.
const uint CLIP_DISABLE_ALL = 0xFFFFFFFFu;

void writeClipDistances(in vec4 planes[4], uint planeCount, vec3 worldPos, uint disableMask) {
    for (uint i = 0u; i < 4u; ++i) {
        bool clips = i < planeCount && (disableMask & (1u << i)) == 0u;
        gl_ClipDistance[i] = clips ? dot(planes[i], vec4(worldPos, 1.0)) : 1.0;
    }
}
