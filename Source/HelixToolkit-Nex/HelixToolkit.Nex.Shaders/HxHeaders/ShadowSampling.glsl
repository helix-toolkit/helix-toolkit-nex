// ============================================================================
// Directional cascaded shadow map sampling.
// Requires HxHeaders/HeaderFrag.glsl and HxHeaders/ForwardPlusConstants.glsl.
// ============================================================================

// Upper bound on the soft-shadow filter taps.
const uint SHADOW_MAX_FILTER_SAMPLES = 64u;

// Rotation by the golden angle (2.39996 rad): consecutive taps of a Vogel spiral.
const vec2 SHADOW_GOLDEN_ROTATION = vec2(-0.73736887, 0.67549029);

// Largest depth correction a filter tap may apply for a sloped receiver, in NDC depth. Limits the
// correction on surfaces seen edge-on by the light, where the plane slope grows without bound.
const float SHADOW_MAX_RECEIVER_SLOPE_OFFSET = 0.02;

// Distance of a world position along the camera forward axis.
float shadowViewDistance(in mat4 view, in vec3 worldPos) {
    return -(view * vec4(worldPos, 1.0)).z;
}

// Per-pixel noise in [0, 1) that rotates the filter disk, trading banding for fine grain.
float shadowInterleavedGradientNoise(in vec2 pixel) {
    return fract(52.9829189 * fract(dot(pixel, vec2(0.06711056, 0.00583715))));
}

// Change of the receiver's light-space depth per unit of tile uv, assuming the receiver is the plane
// through the shaded point with normal N. Each filter tap compares against the depth of that plane at
// the tap instead of the center depth, so wide kernels do not self-shadow sloped surfaces.
// Valid for orthographic light projections (no perspective divide).
vec2 shadowReceiverDepthSlope(in mat4 lightViewProjection, in vec3 N) {
    vec3 T = normalize(abs(N.y) < 0.99 ? cross(N, vec3(0.0, 1.0, 0.0)) : cross(N, vec3(1.0, 0.0, 0.0)));
    vec3 B = cross(N, T);
    vec3 dT = (lightViewProjection * vec4(T, 0.0)).xyz;
    vec3 dB = (lightViewProjection * vec4(B, 0.0)).xyz;
    // NDC xy to tile uv: u = 0.5x + 0.5, v = 0.5 - 0.5y (the viewport flips Y).
    vec2 uT = vec2(0.5 * dT.x, -0.5 * dT.y);
    vec2 uB = vec2(0.5 * dB.x, -0.5 * dB.y);
    float det = uT.x * uB.y - uB.x * uT.y;
    // det = |uT| |uB| sin(angle between them). The lengths scale with 1 / cascade size, so compare
    // the sine alone: it is ~0 only when the plane is edge-on to the light, for any cascade size.
    if (abs(det) <= 1e-3 * length(uT) * length(uB)) {
        return vec2(0.0);
    }
    return vec2(uB.y * dT.z - uT.y * dB.z, uT.x * dB.z - uB.x * dT.z) / det;
}

// Per-pixel values shared by every filter tap.
struct ShadowTapFrame {
    vec2 uv;              // Receiver position in the cascade tile.
    vec2 tileMin;         // Tap clamp range inside the tile.
    vec2 tileMax;
    vec2 depthSlope;      // Receiver-plane depth change per tile uv.
    float radiusUv;       // Filter radius in tile uv.
    float refDepth;       // Receiver depth at the center.
    float cascade;        // Cascade index (tile column).
    float invCascadeCount;
    float invSamples;
};

vec2 shadowRotateGolden(in vec2 direction) {
    return vec2(
        direction.x * SHADOW_GOLDEN_ROTATION.x - direction.y * SHADOW_GOLDEN_ROTATION.y,
        direction.x * SHADOW_GOLDEN_ROTATION.y + direction.y * SHADOW_GOLDEN_ROTATION.x
    );
}

// Atlas uv and reference depth of filter tap i of the Vogel spiral (radius sqrt((i + 0.5) / n)).
vec3 shadowTapCoord(in ShadowTapFrame f, uint i, in vec2 direction) {
    float r = sqrt((float(i) + 0.5) * f.invSamples);
    vec2 tileUv = clamp(f.uv + direction * (r * f.radiusUv), f.tileMin, f.tileMax);
    float slopeOffset = clamp(
        dot(f.depthSlope, tileUv - f.uv),
        -SHADOW_MAX_RECEIVER_SLOPE_OFFSET,
        SHADOW_MAX_RECEIVER_SLOPE_OFFSET
    );
    return vec3((f.cascade + tileUv.x) * f.invCascadeCount, tileUv.y, f.refDepth + slopeOffset);
}

// Returns the lit fraction in [0, 1] of a world position in one cascade of the shadow atlas.
float sampleShadowCascade(in ShadowConstants s, uint cascade, in vec3 worldPos, in vec3 normal) {
    mat4 lightViewProjection = s.lightViewProjection[cascade];
    vec4 clip = lightViewProjection * vec4(worldPos, 1.0);
    vec3 ndc = clip.xyz / clip.w;
    // The viewport flips Y (see ICommandBuffer.BindViewport), so NDC +Y lands on texture row 0.
    vec2 uv = vec2(ndc.x * 0.5 + 0.5, 0.5 - ndc.y * 0.5);
    // Outside the cascade box nothing was rendered, so treat it as lit. ndc.z > 1 is closer to the
    // light than the extruded near plane, ndc.z < 0 is beyond the far plane (reverse-Z).
    if (any(lessThan(uv, vec2(0.0))) || any(greaterThan(uv, vec2(1.0))) || ndc.z < 0.0 || ndc.z > 1.0) {
        return 1.0;
    }

    // Square cascade tiles: the tile resolution is the atlas height.
    float tileTexel = 1.0 / float(textureBindlessSize2D(s.shadowMapTexIndex).y);
    float invCascadeCount = 1.0 / float(s.cascadeCount);
    // Keep every tap inside this cascade's tile so the filter never reads a neighbouring cascade.
    vec2 tileMin = vec2(0.5 * tileTexel);
    vec2 tileMax = vec2(1.0 - 0.5 * tileTexel);
    // Reverse-Z: a larger reference depth is closer to the light, so the bias moves the receiver
    // toward the light. The sampler compares reference >= stored, i.e. lit when not occluded.
    float refDepth = ndc.z + s.depthBias;

    uint samples = min(s.filterSamples, SHADOW_MAX_FILTER_SAMPLES);
    if (samples <= 1u || s.filterRadius <= 0.0) {
        // Hard shadow: one hardware-filtered (2x2) comparison.
        vec2 tileUv = clamp(uv, tileMin, tileMax);
        vec2 atlasUv = vec2((float(cascade) + tileUv.x) * invCascadeCount, tileUv.y);
        return textureBindless2DShadow(s.shadowMapTexIndex, s.shadowSamplerIndex, vec3(atlasUv, refDepth));
    }

    // The filter radius is in world units, so the penumbra has the same width in every cascade. A
    // tile spans (texel world size / tile texel) world units. At least 1.5 texels so far cascades
    // still filter; at most a tenth of the tile to bound texture-cache misses.
    float tileWorldSize = s.cascadeTexelSizes[cascade] / tileTexel;
    float radiusUv = clamp(s.filterRadius / tileWorldSize, 1.5 * tileTexel, 0.1);
    vec2 depthSlope = shadowReceiverDepthSlope(lightViewProjection, normalize(normal));

    // Vogel spiral: tap i at radius sqrt((i + 0.5) / n), each rotated by the golden angle, starting
    // from a per-pixel random angle.
    float angle = shadowInterleavedGradientNoise(gl_FragCoord.xy) * 6.28318531;
    vec2 direction = vec2(cos(angle), sin(angle));
    float invSamples = 1.0 / float(samples);
    ShadowTapFrame frame = ShadowTapFrame(
        uv, tileMin, tileMax, depthSlope, radiusUv, refDepth, float(cascade), invCascadeCount, invSamples
    );
    // Taps are issued four at a time: the four lookups are independent, so their latency overlaps.
    // A loop with one lookup per iteration (the count is only known at run time, so it cannot be
    // unrolled) waits for every fetch in turn.
    float lit = 0.0;
    uint i = 0u;
    for (; i + 4u <= samples; i += 4u) {
        vec3 t0 = shadowTapCoord(frame, i, direction);
        direction = shadowRotateGolden(direction);
        vec3 t1 = shadowTapCoord(frame, i + 1u, direction);
        direction = shadowRotateGolden(direction);
        vec3 t2 = shadowTapCoord(frame, i + 2u, direction);
        direction = shadowRotateGolden(direction);
        vec3 t3 = shadowTapCoord(frame, i + 3u, direction);
        direction = shadowRotateGolden(direction);
        float l0 = textureBindless2DShadow(s.shadowMapTexIndex, s.shadowSamplerIndex, t0);
        float l1 = textureBindless2DShadow(s.shadowMapTexIndex, s.shadowSamplerIndex, t1);
        float l2 = textureBindless2DShadow(s.shadowMapTexIndex, s.shadowSamplerIndex, t2);
        float l3 = textureBindless2DShadow(s.shadowMapTexIndex, s.shadowSamplerIndex, t3);
        lit += (l0 + l1) + (l2 + l3);
    }
    for (; i < samples; ++i) {
        lit += textureBindless2DShadow(s.shadowMapTexIndex, s.shadowSamplerIndex, shadowTapCoord(frame, i, direction));
        direction = shadowRotateGolden(direction);
    }
    return lit * invSamples;
}

// Returns the light visibility in [0, 1] of a world position for the shadow-casting directional light.
// lightDirection is the direction the light travels (from the light toward the scene).
float computeDirectionalShadow(in ShadowConstants s, in mat4 view, in vec3 worldPos, in vec3 normal, in vec3 lightDirection) {
    if (s.enabled == 0u || s.cascadeCount == 0u) {
        return 1.0;
    }
    float viewDistance = shadowViewDistance(view, worldPos);
    if (viewDistance > s.maxDistance) {
        return 1.0;
    }

    uint cascade = s.cascadeCount - 1u;
    for (uint i = 0u; i < s.cascadeCount; ++i) {
        if (viewDistance <= s.cascadeSplits[i]) {
            cascade = i;
            break;
        }
    }

    // Normal offset: push the receiver off the surface by a few texels of this cascade, more at
    // grazing angles where self-shadowing acne appears.
    vec3 N = normalize(normal);
    float NdotL = clamp(dot(N, -normalize(lightDirection)), 0.0, 1.0);
    float offsetTexels = s.normalBias * (1.0 - 0.5 * NdotL);
    vec3 receiver = worldPos + N * (offsetTexels * s.cascadeTexelSizes[cascade]);

    float visibility = sampleShadowCascade(s, cascade, receiver, N);

    // Fade out toward the shadow distance so the shadow edge does not pop.
    float fade = clamp((viewDistance - s.fadeStart) / max(s.maxDistance - s.fadeStart, 1e-4), 0.0, 1.0);
    visibility = mix(visibility, 1.0, fade);
    return mix(1.0, visibility, s.strength);
}
