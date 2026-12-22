namespace HelixToolkit.Nex.Rendering;

/// <summary>
/// Cascaded shadow map settings of one <see cref="RenderContext"/> (viewport), used when a
/// <see cref="RenderNodes.ShadowMapNode"/> is in the pipeline.
/// <para>
/// One directional light (<see cref="LightIndex"/>) casts shadows. The camera view range up to
/// <see cref="MaxDistance"/> is split into <see cref="CascadeCount"/> cascades. Each cascade is an
/// orthographic light view rendered into its own <see cref="TileResolution"/>-square tile of a depth
/// atlas.
/// </para>
/// </summary>
public sealed class ShadowMapConfig
{
    /// <summary>
    /// The maximum number of cascades.
    /// </summary>
    public const int MaxCascades = 4;

    /// <summary>
    /// The maximum width in texels of the shadow atlas, which holds the cascades side by side. The atlas
    /// is also kept within the device's 2D image limit (<see cref="DeviceMaxImageDimension2D"/>).
    /// </summary>
    public const uint MaxAtlasWidth = 16384;

    private readonly ShadowCascade[] _cascades = new ShadowCascade[MaxCascades];
    private uint _resolution = 2048;
    private int _cascadeCount = 3;

    /// <summary>
    /// Gets or sets a value indicating whether shadows are rendered. Defaults to <see langword="true"/>,
    /// so adding a <see cref="RenderNodes.ShadowMapNode"/> is enough to enable them.
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Gets or sets the index of the directional light that casts shadows. Defaults to 0.
    /// </summary>
    public uint LightIndex { get; set; } = 0;

    /// <summary>
    /// Gets or sets the requested resolution in texels of each (square) cascade, from 64 to 8192.
    /// Defaults to 2048. The resolution actually used is <see cref="TileResolution"/>, which also keeps
    /// the atlas within <see cref="MaxAtlasWidth"/>.
    /// Changing it reallocates the shadow atlas, skipping shadows for one frame.
    /// </summary>
    public uint Resolution
    {
        get => _resolution;
        set => _resolution = Math.Clamp(value, 64u, 8192u);
    }

    /// <summary>
    /// Gets the maximum 2D image dimension of the device the shadow atlas is allocated on.
    /// <see cref="MaxAtlasWidth"/> until the atlas is first allocated, then the device limit
    /// (<see cref="IContext.GetMaxImageDimension2D"/>).
    /// </summary>
    public uint DeviceMaxImageDimension2D { get; internal set; } = MaxAtlasWidth;

    /// <summary>
    /// Gets the resolution in texels of each cascade tile: <see cref="Resolution"/>, reduced so that
    /// <see cref="CascadeCount"/> tiles side by side fit in both <see cref="MaxAtlasWidth"/> and
    /// <see cref="DeviceMaxImageDimension2D"/> (e.g. 8192 with 4 cascades gives 4096).
    /// </summary>
    public uint TileResolution =>
        Math.Max(
            1u,
            Math.Min(
                _resolution,
                Math.Min(MaxAtlasWidth, DeviceMaxImageDimension2D) / (uint)_cascadeCount
            )
        );

    /// <summary>
    /// Gets or sets the number of cascades, from 1 to <see cref="MaxCascades"/>. Defaults to 3.
    /// Changing it reallocates the shadow atlas, skipping shadows for one frame.
    /// </summary>
    public int CascadeCount
    {
        get => _cascadeCount;
        set => _cascadeCount = Math.Clamp(value, 1, MaxCascades);
    }

    /// <summary>
    /// Gets or sets the view distance from the camera up to which shadows are rendered. Defaults to 100.
    /// Also clamped to the camera far plane.
    /// </summary>
    public float MaxDistance { get; set; } = 100f;

    /// <summary>
    /// Gets or sets the blend between uniform (0) and logarithmic (1) cascade splits. Defaults to 0.75.
    /// Logarithmic splits spend more resolution close to the camera.
    /// </summary>
    public float SplitLambda { get; set; } = 0.75f;

    /// <summary>
    /// Gets or sets how far, in world units, each cascade's light volume extends toward the light past
    /// the cascade bounds, so that casters outside the camera view still cast into it.
    /// 0 (the default) uses <see cref="MaxDistance"/>.
    /// </summary>
    public float CasterExtrusion { get; set; } = 0f;

    /// <summary>
    /// Gets or sets a value indicating whether cascades are stabilized: fitted to a bounding sphere and
    /// snapped to whole shadow-map texels, so shadow edges do not shimmer as the camera moves or turns.
    /// Defaults to <see langword="true"/>.
    /// </summary>
    public bool StabilizeCascades { get; set; } = true;

    /// <summary>
    /// Gets or sets the constant depth bias applied while rendering casters, in depth-buffer units.
    /// Pushes casters away from the light to prevent self-shadowing acne. Defaults to 1.
    /// </summary>
    public float DepthBias { get; set; } = 1f;

    /// <summary>
    /// Gets or sets the slope-scaled depth bias applied while rendering casters. Grows with the surface
    /// slope relative to the light. Defaults to 2.
    /// </summary>
    public float SlopeScaledDepthBias { get; set; } = 2f;

    /// <summary>
    /// Gets or sets the receiver offset along its normal, in shadow-map texels of its cascade.
    /// Defaults to 1.5.
    /// </summary>
    public float NormalBias { get; set; } = 1.5f;

    /// <summary>
    /// The maximum number of soft-shadow filter taps.
    /// </summary>
    public const int MaxFilterSamples = 64;

    private int _filterSamples = 16;

    /// <summary>
    /// Gets or sets the soft-shadow radius in world units: the shadow edge is blurred over a disk of
    /// this radius, with the same width in every cascade (at least 1.5 texels of the cascade).
    /// 0 gives hard shadows (one hardware-filtered tap). Defaults to 0.05.
    /// </summary>
    public float Softness { get; set; } = 0.05f;

    /// <summary>
    /// Gets or sets the number of filter taps used for soft shadows, from 1 (hard) to
    /// <see cref="MaxFilterSamples"/>. More taps give smoother penumbrae at a higher shading cost.
    /// The taps lie on a disk rotated per pixel, so few taps show as fine grain rather than banding.
    /// Defaults to 16.
    /// </summary>
    public int FilterSamples
    {
        get => _filterSamples;
        set => _filterSamples = Math.Clamp(value, 1, MaxFilterSamples);
    }

    /// <summary>
    /// Gets or sets how dark shadows are, from 0 (no effect) to 1 (the light is fully blocked).
    /// Defaults to 1.
    /// </summary>
    public float Strength { get; set; } = 1f;

    /// <summary>
    /// Gets or sets the fraction of the shadow distance over which shadows fade out toward
    /// <see cref="MaxDistance"/>. Defaults to 0.1.
    /// </summary>
    public float FadeFraction { get; set; } = 0.1f;

    /// <summary>
    /// Gets the cascades fitted for the current frame. Empty while shadows are inactive.
    /// Updated by <see cref="RenderNodes.PrepareNode"/> each frame.
    /// </summary>
    public ReadOnlySpan<ShadowCascade> Cascades => _cascades.AsSpan(0, ActiveCascadeCount);

    /// <summary>
    /// Gets the number of cascades fitted for the current frame. 0 while shadows are inactive.
    /// </summary>
    public int ActiveCascadeCount { get; private set; }

    /// <summary>
    /// Gets the tile resolution the shadow atlas of this context was allocated with (0 if none yet).
    /// </summary>
    public uint AllocatedResolution { get; internal set; }

    /// <summary>
    /// Gets the cascade count the shadow atlas of this context was allocated with (0 if none yet).
    /// </summary>
    public int AllocatedCascadeCount { get; internal set; }

    /// <summary>
    /// Gets a value indicating whether the allocated shadow atlas matches <see cref="TileResolution"/>
    /// and <see cref="CascadeCount"/>.
    /// </summary>
    public bool IsAtlasCurrent =>
        AllocatedResolution == TileResolution && AllocatedCascadeCount == CascadeCount;

    /// <summary>
    /// Fits the cascades of this frame to the camera and the light.
    /// </summary>
    /// <param name="camera">The camera parameters of the frame.</param>
    /// <param name="lightDirection">The direction the light travels, in world space.</param>
    /// <returns>The number of cascades fitted. 0 if the camera or light cannot be fitted.</returns>
    public int UpdateCascades(in CameraParams camera, Vector3 lightDirection)
    {
        ActiveCascadeCount = CascadedShadowMaps.FitCascades(camera, lightDirection, this, _cascades);
        return ActiveCascadeCount;
    }

    /// <summary>
    /// Clears the cascades, making shadows inactive for the current frame.
    /// </summary>
    public void ClearCascades()
    {
        ActiveCascadeCount = 0;
    }
}
