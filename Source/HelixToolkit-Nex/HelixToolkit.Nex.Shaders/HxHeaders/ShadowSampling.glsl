// ============================================================================
// Directional cascaded shadow map sampling.
// Requires HxHeaders/HeaderFrag.glsl and HxHeaders/ForwardPlusConstants.glsl.
// ============================================================================

// Largest PCF radius in texels. Keeps the kernel at most 7x7 taps.
const int SHADOW_MAX_PCF_RADIUS = 3;

// Distance of a world position along the camera forward axis.
float shadowViewDistance(in mat4 view, in vec3 worldPos) {
    return -(view * vec4(worldPos, 1.0)).z;
}

// Returns the lit fraction in [0, 1] of a world position in one cascade of the shadow atlas.
float sampleShadowCascade(in ShadowConstants s, uint cascade, in vec3 worldPos) {
    vec4 clip = s.lightViewProjection[cascade] * vec4(worldPos, 1.0);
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
    // Reverse-Z: a larger reference depth is closer to the light, so the bias moves the receiver
    // toward the light. The sampler compares reference >= stored, i.e. lit when not occluded.
    float refDepth = ndc.z + s.depthBias;

    int radius = clamp(int(s.pcfRadius + 0.5), 0, SHADOW_MAX_PCF_RADIUS);
    // Keep every tap inside this cascade's tile so the kernel never reads a neighbouring cascade.
    vec2 tileMin = vec2(0.5 * tileTexel);
    vec2 tileMax = vec2(1.0 - 0.5 * tileTexel);
    float lit = 0.0;
    for (int y = -radius; y <= radius; ++y) {
        for (int x = -radius; x <= radius; ++x) {
            vec2 tileUv = clamp(uv + vec2(x, y) * tileTexel, tileMin, tileMax);
            vec2 atlasUv = vec2((float(cascade) + tileUv.x) * invCascadeCount, tileUv.y);
            lit += textureBindless2DShadow(s.shadowMapTexIndex, s.shadowSamplerIndex, vec3(atlasUv, refDepth));
        }
    }
    float taps = float((2 * radius + 1) * (2 * radius + 1));
    return lit / taps;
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

    float visibility = sampleShadowCascade(s, cascade, receiver);

    // Fade out toward the shadow distance so the shadow edge does not pop.
    float fade = clamp((viewDistance - s.fadeStart) / max(s.maxDistance - s.fadeStart, 1e-4), 0.0, 1.0);
    visibility = mix(visibility, 1.0, fade);
    return mix(1.0, visibility, s.strength);
}
