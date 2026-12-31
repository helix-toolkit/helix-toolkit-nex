#include "HxHeaders/HeaderFrag.glsl"
#include "HxHeaders/LightStruct.glsl"
#include "HxHeaders/PBRFunctions.glsl"
#include "HxHeaders/ForwardPlusConstants.glsl"
#include "HxHeaders/ForwardPlusTile.glsl"
#include "HxHeaders/MeshDraw.glsl"
#include "HxHeaders/PBRProperties.glsl"
#include "HxHeaders/HeaderPackEntity.glsl"
#include "HxHeaders/Atmosphere.glsl"
#include "HxHeaders/ShadowSampling.glsl"

layout(location = 0) in vec3 fragWorldPos;
layout(location = 1) in flat uint materialId;
layout(location = 2) in vec4 fragColor;
#ifdef WIREFRAME_PASS
#else
#ifndef EXCLUDE_MESH_PROPS
layout(location = 3) in vec3 fragNormal;
layout(location = 4) in vec4 fragTangent;
layout(location = 5) in vec2 fragTexCoord;
layout(location = 7) in vec2 fragTexCoord1;
#endif
#endif

// Forces the GPU to check if a pixel is visible *before* running this expensive lighting shader
layout(early_fragment_tests) in; 

#ifdef OUTPUT_DRAW_ID
layout(location = 6) in flat uvec2 fragEntityId;
#endif
// Ensure FragCoord (0,0) is Top-Left to match Compute Shader tile generation
// layout(origin_upper_left) in vec4 gl_FragCoord;

layout(location = 0) out vec4 outColor;

#ifdef OUTPUT_DRAW_ID
layout(location = 1) out vec2 idOut;
#endif

#ifdef TRANSPARENT_PASS
layout(location = 2) out vec4 outAccum;
layout(location = 3) out float outRevealage;
#endif

layout(buffer_reference, std430, buffer_reference_align = 16) readonly buffer FPBuffer {
    FPConstants fpConstants;
};

layout(buffer_reference, std430, buffer_reference_align = 16) readonly buffer MaterialBuffer {
    PBRProperties materials[];
};

layout(buffer_reference, std430, buffer_reference_align = 4) readonly buffer DirectionalLightBuffer {
    DirectionalLights value;
};

layout(buffer_reference, scalar, buffer_reference_align = 8) readonly buffer LightGridBuffer {
    LightGridTile tiles[];
};

layout(buffer_reference, scalar, buffer_reference_align = 2) readonly buffer LightIndexBuffer {
    uint16_t indices[];
};


layout(push_constant) uniform Pc {
    MeshDrawPushConstant value;
} pc;

layout (constant_id = 0) const uint MATERIAL_TYPE = 0; 

// TEMPLATE_CUSTOM_STRUCTS

FPConstants fpConst = FPBuffer(pc.value.fpConstAddress).fpConstants;

// Returns the GPU address of the custom material buffer for this material type.
// Returns 0 if no custom buffer is bound.
uint64_t getCustomMaterialBufferAddress() {
    return pc.value.customMaterialBufferAddress;
}

/*UTILITY_FUNCTIONS_BEGIN*/
PBRProperties getPBRProperties()
{
    MaterialBuffer materialBuf = MaterialBuffer(fpConst.materialBufferAddress);
    return materialBuf.materials[materialId];
}

uint64_t getTimeMs() {
    return fpConst.timeMs;
}

mat4 getViewProjection() {
    return fpConst.viewProjection;
}

mat4 getInvViewProjection() {
    return fpConst.inverseViewProjection;
}

mat4 getView() {
    return fpConst.view;
}

mat4 getInvView() {
    return fpConst.inverseView;
}   

vec3 getCameraPosition() {
    return fpConst.cameraPosition;
}

vec2 getScreenSize() {
    return fpConst.screenDimensions;
}

bool isPointerRingEnabled() {
    return fpConst.pointerRing.enabled != 0;
}

vec3 getPointerRayDirection() {
    return fpConst.pointerRing.rayDirection;
}

vec3 getPointerRayOrigin() {
    return fpConst.pointerRing.rayOrigin;
}

float getPointerRingOuterDistThreshold() {
    return fpConst.pointerRing.outerDistThreshold;
}

float getPointerRingInnerDistThreshold() {
    return fpConst.pointerRing.innerDistThreshold;
}

float getPointerRingColorMix() {
    return fpConst.pointerRing.colorMix;
}

vec3 getPointerRingColor() {
    return fpConst.pointerRing.color;
}

float getFragToPointerRayDistance() {
    vec3 rayOrigin = getPointerRayOrigin();
    vec3 rayDir = normalize(getPointerRayDirection());
    vec3 toFrag = fragWorldPos - rayOrigin;
    float t = dot(toFrag, rayDir);
    vec3 closestPoint = rayOrigin + rayDir * max(t, 0.0);
    return length(fragWorldPos - closestPoint);
}

bool isInPointerRing() {
    float dist = getFragToPointerRayDistance();
    return dist >= getPointerRingInnerDistThreshold() && dist <= getPointerRingOuterDistThreshold();
}

vec3 getViewDirection() {
    return normalize(getCameraPosition() - fragWorldPos);
}

vec4 mixWithPointerRing(in vec4 color) {
    if (isPointerRingEnabled() && isInPointerRing()) {
        vec3 ringColor = getPointerRingColor();
#ifndef EXCLUDE_MESH_PROPS
        // Modulate the ring brightness based on the surface normal vs. view direction,
        // so the ring shades naturally across uneven geometry.
        vec3 N = normalize(fragNormal);
        vec3 V = getViewDirection();
        float NdotV = max(dot(N, V), 0.0);
        ringColor = ringColor * mix(0.2, 1.0, NdotV);
#endif
        color.rgb = mix(color.rgb, ringColor, getPointerRingColorMix());
    }
    return color;
}
#ifndef WIREFRAME_PASS
#ifndef EXCLUDE_MESH_PROPS
// Texture slot bits for PBRProperties.texCoordSets (mirrors C# PBRTextureSlot).
const uint UV_SLOT_ALBEDO = 1u;
const uint UV_SLOT_NORMAL = 2u;
const uint UV_SLOT_METALLIC_ROUGHNESS = 4u;
const uint UV_SLOT_AO = 8u;
const uint UV_SLOT_BUMP = 16u;
const uint UV_SLOT_EMISSIVE = 32u;
const uint UV_SLOT_THICKNESS = 64u;

// Picks TEXCOORD_1 when the slot's bit is set in texCoordSets, otherwise TEXCOORD_0.
vec2 selectTexCoord(uint texCoordSets, uint slot) {
    return (texCoordSets & slot) != 0u ? fragTexCoord1 : fragTexCoord;
}
#endif
#endif
/*UTILITY_FUNCTIONS_END*/

// Custom code injection point
// TEMPLATE_CUSTOM_CODE

// ============================================================================
// Image-Based Lighting (environment cubemap)
// ============================================================================
// Rotate a world-space direction about the Y axis to match the image-based lighting
// source orientation (the environment cubemap's rotation, see psEnvironmentMap.glsl, or
// none for the world-aligned baked sky), so reflections line up with the background.
vec3 rotateEnvDir(in vec3 dir) {
    float s = sin(fpConst.environmentMap.iblRotationY);
    float c = cos(fpConst.environmentMap.iblRotationY);
    return vec3(c * dir.x + s * dir.z, dir.y, -s * dir.x + c * dir.z);
}

// Approximate image-based lighting from the IBL cubemap: the scene environment cubemap,
// or the baked sky atmosphere while it is enabled (see SkyAtmosphereIblNode). Adds a
// diffuse irradiance term (coarsest mip along the surface normal) and a specular
// reflection term (roughness-selected mip along the reflection vector). Gated on
// environmentMap.renderCubeMap so it is a no-op when no source is available or
// image-based lighting is disabled.
vec3 environmentIBL(in PBRMaterial material, in vec3 viewDir) {
    if (fpConst.environmentMap.renderCubeMap == 0u) {
        return vec3(0.0);
    }
    uint envTex = fpConst.environmentMap.iblTexIndex;
    uint envSampler = fpConst.environmentMap.iblSamplerIndex;

    vec3 N = normalize(material.normal);
    vec3 V = normalize(viewDir);
    float NdotV = max(dot(N, V), 0.0);

    // F0: dielectric reflectance for non-metals, base colour for metals.
    vec3 F0 = mix(vec3(material.reflectance), material.albedo, material.metallic);
    vec3 F = fresnelSchlickRoughness(NdotV, F0, material.roughness);
    vec3 kD = (vec3(1.0) - F) * (1.0 - material.metallic);

    float maxLod = float(max(textureBindlessQueryLevelsCube(envTex) - 1, 0));

    // Diffuse irradiance: coarsest mip along the surface normal is a cheap
    // approximation of a pre-integrated irradiance map.
    vec3 irradiance = textureBindlessCubeLod(envTex, envSampler, rotateEnvDir(N), maxLod).rgb;
    vec3 diffuse = irradiance * material.albedo;

    // Specular reflection: roughness selects the pre-blurred mip along the
    // reflection vector.
    vec3 R = reflect(-V, N);
    float specLod = material.roughness * maxLod;
    vec3 prefiltered = textureBindlessCubeLod(envTex, envSampler, rotateEnvDir(R), specLod).rgb;
    vec3 specular = prefiltered * F;

    return (kD * diffuse + specular) * material.ao * fpConst.environmentMap.iblIntensity;
}

// ============================================================================
// Sky atmosphere (see HxHeaders/Atmosphere.glsl)
// ============================================================================
// Primary samples for the aerial-perspective march. Geometry distances are short compared
// to background rays, so far fewer samples than the sky pass are needed.
const int AERIAL_PERSPECTIVE_STEPS = 8;

// Tints the sun directional light (index 0) by the sunlight transmittance at the fragment's
// altitude, giving warm low-sun lighting. No-op unless the atmosphere is enabled and set to
// follow directional light 0.
void atmosphereTintSunLight(inout Light light, uint dirLightIndex) {
    AtmosphereConstants atm = fpConst.atmosphere;
    if (dirLightIndex != 0u || atm.enabled == 0u || atm.sunFromDirectionalLight == 0u) {
        return;
    }
    vec3 sunDir = normalize(-light.direction);
    light.color *= atmosphereSunTransmittance(atm, sunDir, atmosphereAltitude(atm, fragWorldPos));
}

// Aerial perspective: attenuates the surface colour by the atmosphere between the viewer and
// the fragment and adds the in-scattered light along that segment. Call it on the final
// colour of a material's output. No-op when the atmosphere is disabled.
vec4 applyAtmosphere(in vec4 color) {
    if (fpConst.atmosphere.enabled == 0u) {
        return color;
    }
    AtmosphereConstants atm = atmosphereResolveSun(fpConst);
    // March from the near-plane point on this fragment's own view ray rather than from the
    // camera position: for orthographic cameras the rays are parallel and start at different
    // points across the view plane (for perspective the two differ by the near distance only).
    vec4 clip = fpConst.viewProjection * vec4(fragWorldPos, 1.0);
    vec3 rayOrigin = atmosphereUnproject(fpConst.inverseViewProjection, clip.xy / clip.w, 1.0);
    vec3 toFrag = fragWorldPos - rayOrigin;
    float dist = length(toFrag);
    if (dist < 1e-6) {
        return color;
    }
    vec3 inscatter;
    vec3 transmittance;
    integrateAtmosphere(
        atm,
        toFrag / dist,
        atm.sunDirection,
        dist * atm.kmPerUnit * atm.aerialPerspectiveScale,
        atmosphereAltitude(atm, rayOrigin),
        AERIAL_PERSPECTIVE_STEPS,
        0.5,
        false,
        inscatter,
        transmittance
    );
    color.rgb = color.rgb * transmittance + inscatter;
    return color;
}

// Receiver normal for shadow sampling: the interpolated vertex normal, facing the viewer like
// material.normal. Normal and bump maps are left out: they perturb the shading normal, not the plane
// the shadow filter and normal-offset bias must follow, and would self-shadow textured surfaces.
vec3 shadowReceiverNormal(in PBRMaterial material) {
#if !defined(WIREFRAME_PASS) && !defined(EXCLUDE_MESH_PROPS)
    vec3 n = normalize(fragNormal);
    return gl_FrontFacing ? n : -n;
#else
    // Without mesh attributes material.normal is already the geometric normal.
    return material.normal;
#endif
}

vec4 forwardPlusLighting(in PBRMaterial material)
{
    // Forward+ tiled lighting
    vec3 viewDir = getViewDirection();
    vec3 finalC = material.ambient * material.albedo * material.ao;

    // Image-based lighting from the environment cubemap (no-op when disabled).
    finalC += environmentIBL(material, viewDir);

    // Transmission parameters — only relevant for the transparent pass.
#ifdef TRANSPARENT_PASS
    PBRProperties props = getPBRProperties();
    float transmissionDistortion = props.transmissionDistortion;
    float transmissionPower      = props.transmissionPower;
    float transmissionScale      = props.transmissionScale;
    // Only compute transmission for non-opaque, non-metallic fragments that have
    // a non-zero transmissionScale (set from glTF transmissionFactor).
    bool hasTransmission = transmissionScale > 0.0 && material.metallic < 0.5;
    // Per KHR_materials_transmission: transmissionFactor replaces the diffuse lobe.
    // Scale ambient (which is a diffuse approximation) by (1 - transmissionScale).
    if (hasTransmission) {
        finalC *= (1.0 - transmissionScale);
    }
    // Beer-Lambert volumetric absorption (KHR_materials_volume):
    // T(x) = attenuationColor ^ (thickness / attenuationDistance)
    // glTF-consistent sentinel: an infinite distance (+Infinity) means no absorption
    // (transparent glass with no tint) and skips the block. Any finite positive distance
    // enables Beer-Lambert absorption.
    vec3 sssColor = material.albedo;
    if (hasTransmission && props.attenuationDistance > 0.0 && !isinf(props.attenuationDistance)) {
        vec3 ac = clamp(props.attenuationColor, vec3(1e-6), vec3(1.0));
        // A ratio of 1.0 means the light has traveled exactly one attenuationDistance,
        // producing attenuationColor as the tint. Values above 1 darken further.
        float ratio = material.thickness / props.attenuationDistance;
        sssColor = sssColor * pow(ac, vec3(ratio));
    }
#endif
    if (fpConst.lightCount > 0 && fpConst.lightBufferAddress != 0) {
        LightBuffer lightBuf = LightBuffer(fpConst.lightBufferAddress);
        if (fpConst.enabled == 0) {
            for (uint i = 0; i < fpConst.lightCount; ++i) {
                Light light = lightBuf.lights[i];
#ifdef TRANSPARENT_PASS
                finalC += hasTransmission
                    ? calculatePBRLightingTransmissive(material, light, fragWorldPos, viewDir, transmissionScale)
                    : calculatePBRLighting(material, light, fragWorldPos, viewDir);
                if (hasTransmission)
                    finalC += calculateTransmission(material, light, fragWorldPos, viewDir, sssColor, transmissionDistortion, transmissionPower, transmissionScale);
#else
                finalC += calculatePBRLighting(material, light, fragWorldPos, viewDir);
#endif
            }
        } else {
            // Calculate tile coordinates
            // The compute shader flips pixelCoord.y (1.0 - y) before sampling depth,
            // so tile row 0 processes the bottom of the screen.
            // We must flip the fragment's pixel Y in the same pixel space before
            // dividing by tile size. This avoids the asymmetry that arises when
            // screenDimensions is not a multiple of tileSize (the partial tile row
            // must stay on the same screen edge in both shaders).
            uvec2 flippedPixel = uvec2(gl_FragCoord.x, fpConst.screenDimensions.y - 1.0 - gl_FragCoord.y);
            uvec2 tileCoord = flippedPixel / uvec2(fpConst.tileSize);
            tileCoord = min(tileCoord, uvec2(fpConst.tileCountX - 1, fpConst.tileCountY - 1));
            uint tileIndex = tileCoord.y * fpConst.tileCountX + tileCoord.x;

            // Get light list for this tile
            LightGridBuffer lightGrid = LightGridBuffer(fpConst.lightGridBufferAddress);
            LightIndexBuffer lightIndices = LightIndexBuffer(fpConst.lightIndexBufferAddress);
            LightGridTile tile = lightGrid.tiles[tileIndex];
            // tile.lightCount is a PACKED value: the opaque sub-count occupies the low byte
            // (tile.lightCount & 0x00FFu) and the transparent/union sub-count occupies the high
            // byte ((tile.lightCount & 0xFF00u) >> 8). Both sub-lists share the same
            // lightIndexOffset region, with the opaque indices written as a strict prefix of the
            // transparent indices. Select the active sub-count at compile time per render pass.
#if defined(FP_USE_TRANSPARENT_LIGHT_LIST) || defined(TRANSPARENT_PASS) || defined(ALPHA_MASK)
            uint activeLightCount = unpackTransparentLightCount(tile.lightCount);   // transparent / union sub-count
#else
            uint activeLightCount = unpackOpaqueLightCount(tile.lightCount);        // opaque sub-count
#endif
            // Process lights in this tile
            for (uint i = 0; i < activeLightCount; ++i) {
                uint lightIndex = uint(lightIndices.indices[tile.lightIndexOffset + i]);
                Light light = lightBuf.lights[lightIndex];
#ifdef TRANSPARENT_PASS
                finalC += hasTransmission
                    ? calculatePBRLightingTransmissive(material, light, fragWorldPos, viewDir, transmissionScale)
                    : calculatePBRLighting(material, light, fragWorldPos, viewDir);
                if (hasTransmission)
                    finalC += calculateTransmission(material, light, fragWorldPos, viewDir, sssColor, transmissionDistortion, transmissionPower, transmissionScale);
#else
                finalC += calculatePBRLighting(material, light, fragWorldPos, viewDir);
#endif
            }
        }
    }

    if (fpConst.directionalLightsBufferAddress != 0) {
        DirectionalLightBuffer dirLightBuf = DirectionalLightBuffer(fpConst.directionalLightsBufferAddress);
        for (uint i = 0; i < dirLightBuf.value.lightCount; ++i) {
            Light dirLight = DirectionLightToLight(dirLightBuf.value.lights[i]);
            atmosphereTintSunLight(dirLight, i);
            if (i == fpConst.shadow.lightIndex) {
                dirLight.intensity *= computeDirectionalShadow(fpConst.shadow, fpConst.view, fragWorldPos, shadowReceiverNormal(material), dirLight.direction);
            }
#ifdef TRANSPARENT_PASS
            finalC += hasTransmission
                ? calculatePBRLightingTransmissive(material, dirLight, fragWorldPos, viewDir, transmissionScale)
                : calculatePBRLighting(material, dirLight, fragWorldPos, viewDir);
            if (hasTransmission)
                finalC += calculateTransmission(material, dirLight, fragWorldPos, viewDir, sssColor, transmissionDistortion, transmissionPower, transmissionScale);
#else
            finalC += calculatePBRLighting(material, dirLight, fragWorldPos, viewDir);
#endif
        }
    }

#ifdef TRANSPARENT_PASS
    // For transmissive materials in WBOIT, reduce opacity so the composite allows
    // the opaque scene behind to show through. The transmission color contribution
    // is already in finalC via calculateTransmission.
    float finalOpacity = material.opacity;
    if (hasTransmission) {
        // Minimum alpha required for surface specular/Fresnel highlights to
        // survive WBOIT compositing. Per KHR_materials_transmission, transmission
        // replaces only the diffuse lobe; specular/Fresnel reflections must remain
        // visible, so alpha must never collapse fully to zero for these fragments.
        const float ALPHA_FLOOR = 0.05;
        // Thickness modulates how see-through the surface is:
        // thin (thickness≈0) → more transparent, thick → more opaque.
        float thicknessFrac = 1.0 / (1.0 + material.thickness);
        finalOpacity = material.opacity * (1.0 - transmissionScale * thicknessFrac);
        // Raise alpha to a protective floor so thin-walled, fully transmissive
        // surfaces keep their specular/Fresnel highlights. Bound by material.opacity
        // so an intentionally faint material is never forced more opaque than authored.
        finalOpacity = max(finalOpacity, min(material.opacity, ALPHA_FLOOR));
    }
    return vec4(finalC, finalOpacity);
#else
    return vec4(finalC, material.opacity);
#endif
}

// ============================================================================
// CAD-Style Shading
// ============================================================================
// Provides a clean, technical visualization style commonly used in CAD/CAM software.
// Flat shaded CAD-style lighting (uses geometric normal instead of interpolated normal)
// Optimized for clear face separation and true color preservation typical of CAD applications.
vec4 cadStyleLightingFlat(in PBRMaterial material){
    // -------------------------------------------------------------------------
    // 1. Geometric Normal Extraction
    // -------------------------------------------------------------------------
    vec3 geomNormal = material.normal;

    vec3 V = getViewDirection();
    // Ensure the generated face normal points toward the viewer
    if (dot(geomNormal, V) < 0.0) {
        geomNormal = -geomNormal;
    }
    vec3 N = geomNormal;
    float NdotV = max(dot(N, V), 0.0);

    // -------------------------------------------------------------------------
    // 2. CAD Flat Shading Parameters
    // -------------------------------------------------------------------------
    // These are tuned for clear face differentiation and color preservation
    float ambientStrength = 0.15;       // Base illumination
    float diffuseStrength = 0.75;       // Strong diffuse for face angle variation
    float specularStrength = 0.25;      // Moderate specular for surface definition
    float specularShininess = 48.0;     // Tighter specular highlight

    // -------------------------------------------------------------------------
    // 3. Three-Point Lighting Setup (Key, Fill, Back)
    // -------------------------------------------------------------------------
    // Key light: Slightly offset from camera for better face angle differentiation
    vec3 keyLightDir = normalize(V + vec3(0.25, 0.35, 0.15));
    // Fill light: Opposite side, softer
    vec3 fillLightDir = normalize(vec3(-0.6, 0.3, -0.4));
    // Back/rim light: From behind and above
    vec3 backLightDir = normalize(vec3(0.0, 0.5, -1.0));

    // -------------------------------------------------------------------------
    // 4. Diffuse Lighting (Lambertian with half-lambert for shadows)
    // -------------------------------------------------------------------------
    float keyNdotL = max(dot(N, keyLightDir), 0.0);
    float fillNdotL = max(dot(N, fillLightDir), 0.0);

    // Half-Lambert wrapping for softer shadow transition while preserving face angles
    float keyWrap = keyNdotL * 0.8 + 0.2;  // Slight wrap to avoid pure black

    vec3 keyDiffuse = material.albedo * keyWrap * diffuseStrength;
    vec3 fillDiffuse = material.albedo * fillNdotL * 0.2;  // Subtle fill

    // -------------------------------------------------------------------------
    // 5. Specular (Blinn-Phong, energy conserving)
    // -------------------------------------------------------------------------
    vec3 H = normalize(V + keyLightDir);
    float NdotH = max(dot(N, H), 0.0);
    float normFactor = (specularShininess + 2.0) / 8.0;
    float spec = pow(NdotH, specularShininess) * normFactor;

    // Fresnel for edge highlights
    float F0 = mix(0.04, 0.5, material.metallic);
    float fresnel = F0 + (1.0 - F0) * pow(1.0 - NdotV, 5.0);
    vec3 specular = vec3(1.0) * spec * specularStrength * fresnel;

    // -------------------------------------------------------------------------
    // 6. Edge/Silhouette Enhancement (Dark edge for CAD look)
    // -------------------------------------------------------------------------
    // For flat shading, a subtle darkening at grazing angles creates
    // a "pencil line" effect at face boundaries
    float edgeFactor = 1.0 - pow(1.0 - NdotV, 2.5);
    float edgeDarken = mix(0.7, 1.0, edgeFactor);  // Darken edges by up to 30%

    // Rim highlight for silhouette definition against background
    float rimHighlight = pow(1.0 - NdotV, 4.0) * 0.15;
    vec3 rimColor = vec3(1.0) * rimHighlight * (1.0 - material.metallic);

    // -------------------------------------------------------------------------
    // 7. Ambient (preserves base color)
    // -------------------------------------------------------------------------
    vec3 ambient = material.albedo * material.ambient * ambientStrength * material.ao;

    // -------------------------------------------------------------------------
    // 8. Final Composition
    // -------------------------------------------------------------------------
    vec3 diffuse = (keyDiffuse + fillDiffuse) * edgeDarken;

    // Metallic surfaces: reduce diffuse, rely more on specular
    vec3 finalDiffuse = diffuse * (1.0 - material.metallic * 0.8);
    vec3 finalSpecular = specular * mix(vec3(1.0), material.albedo, material.metallic);

    vec3 finalColor = ambient + finalDiffuse + finalSpecular + rimColor + material.emissive;

    return vec4(finalColor, material.opacity);
}

vec4 debugTileLighting()
{
    if (fpConst.lightCount == 0 || fpConst.lightBufferAddress == 0) {
        return vec4(0.0, 0.0, 0.0, 1.0);
    }
    // Calculate tile coordinates — flip in pixel space to match compute shader
    uvec2 flippedPixel = uvec2(gl_FragCoord.x, fpConst.screenDimensions.y - 1.0 - gl_FragCoord.y);
    uvec2 tileCoord = flippedPixel / uvec2(fpConst.tileSize);
    tileCoord = min(tileCoord, uvec2(fpConst.tileCountX - 1, fpConst.tileCountY - 1));
    uint tileIndex = tileCoord.y * fpConst.tileCountX + tileCoord.x;
    // Get light list for this tile
    LightGridBuffer lightGrid = LightGridBuffer(fpConst.lightGridBufferAddress);
    LightIndexBuffer lightIndices = LightIndexBuffer(fpConst.lightIndexBufferAddress);
    LightGridTile tile = lightGrid.tiles[tileIndex];
    // tile.lightCount is PACKED: opaque sub-count in the low byte (& 0x00FFu) and the
    // transparent/union sub-count in the high byte ((& 0xFF00u) >> 8). Mask out the active
    // sub-count with the SAME compile-time selection as the lighting loop so the packed high
    // byte does not corrupt the heat-map normalization.
#if defined(FP_USE_TRANSPARENT_LIGHT_LIST) || defined(TRANSPARENT_PASS) || defined(ALPHA_MASK)
    uint activeLightCount = unpackTransparentLightCount(tile.lightCount);   // transparent / union sub-count
#else
    uint activeLightCount = unpackOpaqueLightCount(tile.lightCount);        // opaque sub-count
#endif
    // Visualize number of lights in the tile
    float lightCountNormalized = float(activeLightCount) / float(fpConst.maxLightsPerTile);
    if (activeLightCount == 0) {
        return vec4(0.0, 0.0, 0.0, 1.0);
    } else {
        // Gradient: Blue -> Green -> Red
        vec3 blue = vec3(0.0, 0.0, 1.0);
        vec3 green = vec3(0.0, 1.0, 0.0);
        vec3 red = vec3(1.0, 0.0, 0.0);
        
        vec3 color;
        if (lightCountNormalized < 0.5) {
            color = mix(blue, green, lightCountNormalized * 2.0);
        } else {
            color = mix(green, red, (lightCountNormalized - 0.5) * 2.0);
        }
        return vec4(color, 1.0);
    }
}

// Template function to create final PBR material properties
PBRMaterial createPBRMaterial()
{

/*TEMPLATE_CREATE_PBR_MATERIAL_IMPL_START*/
    PBRProperties props = getPBRProperties();
    PBRMaterial material;
    material.albedo = props.albedo;
    material.roughness = props.roughness;
    material.metallic = props.metallic;
    material.ao = props.ao;
    material.emissive = props.emissive;
    material.opacity = props.opacity;
    material.ambient = props.ambient;
    material.clearCoatStrength = props.clearCoatStrength;
    material.clearCoatRoughness = props.clearCoatRoughness;
    material.reflectance = max(props.reflectance, 0.0);

#ifndef EXCLUDE_MESH_PROPS
    if (props.albedoTexIndex > 0)
    {
        vec4 albedo = textureBindless2D(props.albedoTexIndex, props.samplerIndex, selectTexCoord(props.texCoordSets, UV_SLOT_ALBEDO));
        // Per glTF spec: final alpha = baseColorFactor.a * baseColorTexture.a
        // Apply texture alpha to material opacity for correct alpha masking/blending
        material.opacity = material.opacity * albedo.a;
#ifdef ALPHA_MASK
        if (material.opacity < props.alphaCutoff)
        {
            discard;
        }
#endif
        material.albedo = material.albedo * albedo.rgb;
    }
    if (props.metallicRoughnessTexIndex > 0)
    {
        vec2 omr = textureBindless2D(props.metallicRoughnessTexIndex, props.samplerIndex, selectTexCoord(props.texCoordSets, UV_SLOT_METALLIC_ROUGHNESS)).gb;
        // glTF channel packing: G = Roughness, B = Metallic
        material.roughness = omr.x;
        material.metallic  = omr.y;
    }
    if (props.aoTexIndex > 0)
    {
        // glTF channel packing: R = Ambient Occlusion
        material.ao = material.ao * textureBindless2D(props.aoTexIndex, props.samplerIndex, selectTexCoord(props.texCoordSets, UV_SLOT_AO)).r;
    }
    if (props.emissiveTexIndex > 0)
    {
        material.emissive = material.emissive * textureBindless2D(props.emissiveTexIndex, props.samplerIndex, selectTexCoord(props.texCoordSets, UV_SLOT_EMISSIVE)).rgb;
    }
    // Thickness: G channel * thicknessFactor (glTF spec: stored in G, multiplied with factor).
    // 0 = thin-walled (max transmission), >0 = volumetric. Kept in mesh/world-space units.
    material.thickness = (props.thicknessTexIndex > 0)
        ? textureBindless2D(props.thicknessTexIndex, props.samplerIndex, selectTexCoord(props.texCoordSets, UV_SLOT_THICKNESS)).g * props.thicknessFactor
        : props.thicknessFactor;
    vec3 baseNormal = normalize(fragNormal);
    vec3 finalNormal = baseNormal;

    if (props.normalTexIndex > 0) {
        vec3 normalMap = textureBindless2D(props.normalTexIndex, props.samplerIndex, selectTexCoord(props.texCoordSets, UV_SLOT_NORMAL)).xyz * 2.0 - 1.0;
        vec3 N = normalize(fragNormal);
        vec3 T = normalize(fragTangent.xyz - dot(fragTangent.xyz, N) * N);
        vec3 B = cross(N, T) * fragTangent.w;
        mat3 TBN = mat3(T, B, N);
        finalNormal = normalize(TBN * normalMap);
    }
    if (props.bumpTexIndex > 0 )
    {
        float h = textureBindless2D(props.bumpTexIndex, props.samplerIndex, selectTexCoord(props.texCoordSets, UV_SLOT_BUMP)).r;
        // 1. Get screen-space derivatives of world position and height
        vec3 dpdx = dFdx(fragWorldPos);
        vec3 dpdy = dFdy(fragWorldPos);
        float dhdx = dFdx(h);
        float dhdy = dFdy(h);

        // 2. Construct local geometry basis (Right-Handed)
        // r1 and r2 represent the 'tilt' directions on the plane of the triangle
        vec3 r1 = cross(dpdy, baseNormal);
        vec3 r2 = cross(baseNormal, dpdx);

        // 3. Calculate the surface gradient 
        // We divide by the determinant (dot(dpdx, r1)) to keep the scale consistent 
        // regardless of distance or perspective distortion.
        float det = dot(dpdx, r1);
        // Prevent division by zero while preserving the sign of det to avoid
        // flipping the gradient direction on degenerate/back-facing geometry.
        float epsilon = 0.000001;
        float safeDet = abs(det) < epsilon ? (det >= 0.0 ? epsilon : -epsilon) : det;
        vec3 grad = (r1 * dhdx + r2 * dhdy) / safeDet;

        // 4. Combine the results
        // We perturb the current normal (which might already have normal mapping) 
        // by the bump gradient calculated from the vertex normal basis.
        finalNormal = normalize(finalNormal - props.bumpScale * grad);
    }
    // Flip normal for back faces to support double-sided rendering
    if (!gl_FrontFacing) {
        finalNormal = -finalNormal;
    }
    material.normal = finalNormal;
#else
    {
        vec3 geomNormal = normalize(cross(dFdy(fragWorldPos), dFdx(fragWorldPos)));
        // Flip normal for back faces to support double-sided rendering
        material.normal = gl_FrontFacing ? geomNormal : -geomNormal;
    }
#endif
    material.albedo = mix(material.albedo, fragColor.rgb, props.vertexColorMix);
    return material;
/*TEMPLATE_CREATE_PBR_MATERIAL_IMPL_END*/
}

// Template function to create final PBR material properties with flat normal
PBRMaterial createPBRMaterialFlatNormal()
{
    PBRProperties props = getPBRProperties();
    PBRMaterial material = createPBRMaterial();
    // Override the normal with the geometric normal for flat shading
    material.normal = gl_FrontFacing
        ? normalize(cross(dFdy(fragWorldPos), dFdx(fragWorldPos)))
        : -normalize(cross(dFdy(fragWorldPos), dFdx(fragWorldPos)));
    return material;
}

vec4 nonLitOutputColor(in PBRMaterial material)
{
    return vec4(material.albedo + material.emissive, material.opacity);
}

#ifdef WIREFRAME_PASS
vec4 wireframeColor() {
    return fpConst.wireframeColor;
}
#endif


// Template function to create final color
vec4 outputColor()
{
    if (MATERIAL_TYPE == 1u) {
        PBRMaterial material = createPBRMaterial();
        vec4 color = forwardPlusLighting(material);
        color.rgb += material.emissive; // Add emissive after lighting
        return applyAtmosphere(color);
    }
    {
        return vec4(1.0, 0.0, 1.0, 1.0); // Magenta for unsupported shading model
    }
}


/*TEMPLATE_CUSTOM_MAIN_START*/
void main() {
#ifdef OUTPUT_DRAW_ID
    uint primID = uint(gl_PrimitiveID);
    idOut = packPrimitiveId(fragEntityId, primID);
#endif
#ifdef WIREFRAME_PASS
    vec4 color = wireframeColor();
#else
    vec4 color = outputColor();
#endif
#ifdef TRANSPARENT_PASS
    // Weighted Blended OIT (McGuire & Bavoil 2013)
    // Weight function uses alpha and view-space depth for depth-sensitive ordering.
    
    float alpha = color.a;
    if (alpha < 1e-4) {
        discard; // Skip fully transparent fragments to avoid polluting the buffers.
    }
    // gl_FragCoord.z is in [0, 1] (reversed-Z: 1 = near, 0 = far).
    // Convert to a linear-ish metric for the weight function.
    float z = gl_FragCoord.z;
    float w = clamp(
        pow(min(1.0, alpha * 10.0) + 0.01, 3.0) * 1e8
        * pow(1e-5 + abs(1.0 - z) / 200.0, -3.0),
        1e-2, 3e3
    );
    // RT0 (accum): additive blend (ONE / ONE). Store premultiplied weighted color and weighted alpha.
    outAccum = vec4(color.rgb * alpha * w, alpha * w);
    // RT1 (revealage): blend is ZERO / ONE_MINUS_SRC_COLOR, buffer cleared to 1.
    // Output alpha so the blend hardware computes: dst = dst * (1 - alpha).
    outRevealage = alpha;
#else
    outColor = color;
#endif
}
/*TEMPLATE_CUSTOM_MAIN_END*/
