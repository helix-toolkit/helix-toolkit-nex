
@code_gen
struct PointerRing {
    vec3 rayOrigin; // Pointer ray origin in world space.
    uint enabled; // 0 = disabled, 1 = enabled
    vec3 rayDirection; // Pointer ray direction in world space.
    float outerDistThreshold; // Distance threshold for fragment world position to pointer ray.
    vec3 color; // Color to use for highlighting fragments near the pointer ray.
    float innerDistThreshold; // Inner distance threshold for fragment world position to pointer ray.
    float colorMix; // Mix factor for pointer ray color (0 = no highlight, 1 = full pointer ray color).
    uint _padding0;
    uint _padding1;
    uint _padding2;
};

@code_gen
struct EnvironmentMapConstants {
    uint envTexIndex;      // Bindless index of the environment cubemap.
    uint samplerIndex;     // Bindless index of the cubemap sampler.
    float intensity;       // Linear radiance multiplier applied to the sampled colour.
    float mipLevel;        // Background LOD to sample (0 = sharpest). Enables a soft/blurred backdrop.

    float rotationY;       // Environment yaw rotation about the world Y axis, in radians.
    uint renderCubeMap;    // 0 = skip PBR image-based lighting, 1 = sample iblTexIndex in the PBR shader.
    uint iblTexIndex;      // Bindless index of the cubemap used for PBR image-based lighting (the environment cubemap or the baked sky).
    uint iblSamplerIndex;  // Bindless index of the image-based lighting sampler.

    float iblIntensity;    // Linear radiance multiplier applied to image-based lighting.
    float iblRotationY;    // Yaw rotation applied to image-based lighting lookups, in radians.
    uint _padding0;
    uint _padding1;
};

@code_gen
struct AtmosphereConstants {
    vec3 rayleighBeta;            // Rayleigh scattering coefficient per km (RGB).
    float rayleighScaleHeight;    // Rayleigh density scale height in km.

    vec3 ozoneBetaAbs;            // Ozone absorption coefficient per km (RGB).
    float mieScaleHeight;         // Mie (aerosol) density scale height in km.

    vec3 sunDirection;            // Normalized world-space direction toward the sun (used when not taken from a directional light).
    float sunIntensity;           // Sun radiance multiplier driving sky and haze brightness.

    float mieBeta;                // Mie scattering coefficient per km.
    float mieBetaExt;             // Mie extinction coefficient per km.
    float mieG;                   // Mie phase anisotropy in [0, 1). Higher values give a tighter glow around the sun.
    float atmosphereHeight;       // Atmosphere thickness in km.

    float groundAltitude;         // Altitude of world Y = 0 above the ground, in km.
    float kmPerUnit;              // World units to km conversion (0.001 when one unit is one meter).
    float sunDiscSize;            // Sun disc radius scale (1 = default size).
    float aerialPerspectiveScale; // Multiplier applied to geometry distance for the haze (1 = physical).

    uint enabled;                 // 0 = atmosphere disabled, 1 = enabled.
    uint mieEnabled;              // 0 = skip Mie (aerosol) scattering, 1 = include it.
    uint ozoneEnabled;            // 0 = skip ozone absorption, 1 = include it.
    uint sunFromDirectionalLight; // 1 = sun direction follows directional light 0 and that light is tinted by the atmosphere.

    uint sunIntensityFromDirectionalLight; // 1 = sunIntensity is replaced by directional light 0's intensity times directionalLightIntensityScale.
    float directionalLightIntensityScale;  // Sky sun intensity per unit of directional light intensity.
    uint _padding0;
    uint _padding1;

    vec3 sunColor;                     // Linear RGB sun colour multiplying sky, sun disc and haze radiance.
    uint sunColorFromDirectionalLight; // 1 = sunColor is replaced by directional light 0's colour.
};

// Cascaded shadow map of one directional light. The cascades are laid out side by side
// horizontally in a single depth atlas (cascade i covers u in [i / cascadeCount, (i + 1) / cascadeCount]).
@code_gen
struct ShadowConstants {
    mat4 lightViewProjection[4]; // World to light clip space per cascade (orthographic, reverse-Z).
    vec4 cascadeSplits;          // Far view-space distance of each cascade.
    vec4 cascadeTexelSizes;      // World-space size of one shadow-map texel per cascade.

    uint enabled;                // 0 = no shadows, 1 = sample shadowMapTexIndex.
    uint cascadeCount;           // Number of active cascades (1..4).
    uint shadowMapTexIndex;      // Bindless index of the shadow atlas.
    uint shadowSamplerIndex;     // Bindless index of the depth-comparison sampler.

    uint lightIndex;             // Index of the directional light casting the shadow.
    float depthBias;             // Receiver depth bias. Reverse-Z, so it moves the receiver toward the light.
    float normalBias;            // Receiver offset along its normal, in shadow-map texels.
    float filterRadius;          // Soft-shadow filter radius in world units (0 = a single hardware-filtered tap).

    float fadeStart;             // View distance where shadows start to fade out.
    float maxDistance;           // View distance beyond which nothing is shadowed.
    float strength;              // 0 = shadows have no effect, 1 = fully shadowed.
    uint filterSamples;          // Number of filter taps on the rotated sample disk (1 = a single hardware-filtered tap).
};

@code_gen
struct FPConstants {
    mat4 viewProjection;
    mat4 inverseViewProjection;
    mat4 view;
    mat4 inverseView;

    vec3 cameraPosition;
    float dpiScale;

    vec2 screenDimensions;
    uint lightCount;
    uint tileSize;

    uint tileCountX;
    uint tileCountY;
    uint maxLightsPerTile;
    uint enabled;

    uint64_t timeMs;
    uint64_t meshInfoBufferAddress;

    uint64_t lightBufferAddress;
    uint64_t lightGridBufferAddress;

    uint64_t lightIndexBufferAddress;
    uint64_t materialBufferAddress;

    uint64_t nodeInfoBufferAddress;
    uint64_t directionalLightsBufferAddress;

    vec4 wireframeColor; // RGBA color for global mesh wireframe mode (if enabled)
    PointerRing pointerRing;
    EnvironmentMapConstants environmentMap;
    AtmosphereConstants atmosphere;
    ShadowConstants shadow;

    vec4 clipPlanes[4];  // World-space cross-section planes. Geometry with a negative distance is clipped.
    uint clipPlaneCount; // Number of active planes. 0 = no clipping.
    uint _padding0;
    uint _padding1;
    uint _padding2;
};
