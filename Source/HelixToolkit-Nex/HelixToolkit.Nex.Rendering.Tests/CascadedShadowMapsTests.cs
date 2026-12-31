using System.Numerics;
using HelixToolkit.Nex.Maths;

namespace HelixToolkit.Nex.Rendering.Tests;

/// <summary>
/// Unit tests for <see cref="CascadedShadowMaps.FitCascades"/>: split distances, coverage of the
/// camera frustum slices and texel-snapping stability.
/// </summary>
[TestClass]
[TestCategory("Shadows")]
public class CascadedShadowMapsTests
{
    private const float Fov = MathF.PI / 3f;
    private const float Aspect = 16f / 9f;
    private const float Near = 0.1f;
    private const float Far = 1000f;
    private static readonly Vector3 LightDirection = Vector3.Normalize(new Vector3(-0.4f, -1f, -0.3f));

    private static CameraParams PerspectiveCamera(Vector3 position, Vector3 target)
    {
        var view = Matrix4x4.CreateLookAt(position, target, Vector3.UnitY);
        var projection = MatrixHelper.PerspectiveFovRHReverseZ(Fov, Aspect, Near, Far);
        Matrix4x4.Invert(view, out var invView);
        Matrix4x4.Invert(projection, out var invProjection);
        return new CameraParams(view, projection, invView, invProjection, position, target, Vector3.UnitY, Near, Far);
    }

    private static CameraParams OrthographicCamera(Vector3 position, Vector3 target, float width)
    {
        var view = Matrix4x4.CreateLookAt(position, target, Vector3.UnitY);
        var projection = MatrixHelper.OrthoRHReverseZ(width, width / Aspect, Near, Far);
        Matrix4x4.Invert(view, out var invView);
        Matrix4x4.Invert(projection, out var invProjection);
        return new CameraParams(view, projection, invView, invProjection, position, target, Vector3.UnitY, Near, Far);
    }

    private static ShadowCascade[] Fit(in CameraParams camera, ShadowMapConfig config, Vector3? light = null)
    {
        var cascades = new ShadowCascade[ShadowMapConfig.MaxCascades];
        var count = CascadedShadowMaps.FitCascades(camera, light ?? LightDirection, config, cascades);
        return cascades[..count];
    }

    /// <summary>
    /// World-space corners of the perspective camera frustum between two view distances, computed
    /// from the camera basis independently of the implementation's unprojection.
    /// </summary>
    private static Vector3[] PerspectiveSliceCorners(Vector3 position, Vector3 target, float near, float far)
    {
        var forward = Vector3.Normalize(target - position);
        var right = Vector3.Normalize(Vector3.Cross(forward, Vector3.UnitY));
        var up = Vector3.Cross(right, forward);
        var tan = MathF.Tan(Fov * 0.5f);
        var corners = new List<Vector3>();
        foreach (var d in new[] { near, far })
        {
            foreach (var sx in new[] { -1f, 1f })
            {
                foreach (var sy in new[] { -1f, 1f })
                {
                    corners.Add(position + forward * d + right * (sx * d * tan * Aspect) + up * (sy * d * tan));
                }
            }
        }
        return [.. corners];
    }

    private static void AssertInsideLightVolume(in ShadowCascade cascade, Vector3 point, string label)
    {
        var clip = Vector4.Transform(new Vector4(point, 1f), cascade.ViewProjection);
        var ndc = new Vector3(clip.X, clip.Y, clip.Z) / clip.W;
        const float eps = 1e-3f;
        Assert.IsTrue(MathF.Abs(ndc.X) <= 1f + eps, $"{label}: x {ndc.X} outside [-1, 1]");
        Assert.IsTrue(MathF.Abs(ndc.Y) <= 1f + eps, $"{label}: y {ndc.Y} outside [-1, 1]");
        Assert.IsTrue(ndc.Z >= -eps && ndc.Z <= 1f + eps, $"{label}: z {ndc.Z} outside [0, 1]");
    }

    [TestMethod]
    public void FitCascades_Perspective_SplitsIncreaseAndEndAtMaxDistance()
    {
        var config = new ShadowMapConfig { CascadeCount = 4, MaxDistance = 80f };
        var cascades = Fit(PerspectiveCamera(new Vector3(0, 5, 10), Vector3.Zero), config);

        Assert.AreEqual(4, cascades.Length);
        Assert.AreEqual(Near, cascades[0].SplitNear, 1e-4f, "The first cascade starts at the near plane.");
        for (var i = 0; i < cascades.Length; ++i)
        {
            Assert.IsTrue(cascades[i].SplitFar > cascades[i].SplitNear, $"cascade {i} range is empty");
            if (i > 0)
            {
                Assert.AreEqual(cascades[i - 1].SplitFar, cascades[i].SplitNear, 1e-4f, $"cascade {i} is not contiguous");
                Assert.IsTrue(cascades[i].TexelWorldSize >= cascades[i - 1].TexelWorldSize, "farther cascades cover more area per texel");
            }
        }
        Assert.AreEqual(80f, cascades[^1].SplitFar, 1e-4f, "The last cascade ends at MaxDistance.");
    }

    [TestMethod]
    public void FitCascades_MaxDistanceBeyondFarPlane_ClampsToFarPlane()
    {
        var config = new ShadowMapConfig { CascadeCount = 2, MaxDistance = 5000f };
        var cascades = Fit(PerspectiveCamera(new Vector3(0, 5, 10), Vector3.Zero), config);

        Assert.AreEqual(Far, cascades[^1].SplitFar, 1e-2f);
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(3)]
    [DataRow(4)]
    public void FitCascades_Perspective_EachSliceIsInsideItsLightVolume(int cascadeCount)
    {
        var position = new Vector3(3, 4, 12);
        var target = new Vector3(-1, 0, 0);
        var config = new ShadowMapConfig { CascadeCount = cascadeCount, MaxDistance = 60f };
        var cascades = Fit(PerspectiveCamera(position, target), config);

        Assert.AreEqual(cascadeCount, cascades.Length);
        for (var i = 0; i < cascades.Length; ++i)
        {
            var corners = PerspectiveSliceCorners(position, target, cascades[i].SplitNear, cascades[i].SplitFar);
            for (var c = 0; c < corners.Length; ++c)
            {
                AssertInsideLightVolume(cascades[i], corners[c], $"cascade {i} corner {c}");
            }
        }
    }

    [TestMethod]
    public void FitCascades_Stabilized_SnappingKeepsSliceInsideCascade()
    {
        // At 64 texels one texel is ~3% of the cascade, so a snap without margin pushes slice corners
        // visibly outside. Sweep camera positions so the snap offset covers the whole texel.
        var config = new ShadowMapConfig { CascadeCount = 3, MaxDistance = 40f, Resolution = 64 };
        for (var step = 0; step < 64; ++step)
        {
            var position = new Vector3(step * 0.173f, 4f + step * 0.031f, 12f - step * 0.097f);
            var target = position + new Vector3(-0.3f, -0.4f, -1f);
            var cascades = Fit(PerspectiveCamera(position, target), config);
            for (var i = 0; i < cascades.Length; ++i)
            {
                foreach (var corner in PerspectiveSliceCorners(position, target, cascades[i].SplitNear, cascades[i].SplitFar))
                {
                    var clip = Vector4.Transform(new Vector4(corner, 1f), cascades[i].ViewProjection);
                    var ndc = new Vector2(clip.X, clip.Y) / clip.W;
                    Assert.IsTrue(
                        MathF.Abs(ndc.X) <= 1f + 1e-4f && MathF.Abs(ndc.Y) <= 1f + 1e-4f,
                        $"step {step} cascade {i}: corner at ndc {ndc} is outside the cascade"
                    );
                }
            }
        }
    }

    [TestMethod]
    public void FitCascades_SmallScene_ScalesWithScene()
    {
        // The same view at 1/16 scale (a power of two, so the radius quantization lines up exactly)
        // must give cascades 1/16 the size. A fixed quantization step would inflate the small ones.
        const float scale = 1f / 16f;
        static CameraParams Camera(float s)
        {
            var position = new Vector3(0, 3, 10) * s;
            var view = Matrix4x4.CreateLookAt(position, Vector3.Zero, Vector3.UnitY);
            var projection = MatrixHelper.PerspectiveFovRHReverseZ(Fov, Aspect, Near * s, Far * s);
            Matrix4x4.Invert(view, out var invView);
            Matrix4x4.Invert(projection, out var invProjection);
            return new CameraParams(view, projection, invView, invProjection, position, Vector3.Zero, Vector3.UnitY, Near * s, Far * s);
        }

        var full = Fit(Camera(1f), new ShadowMapConfig { CascadeCount = 3, MaxDistance = 5f });
        var small = Fit(Camera(scale), new ShadowMapConfig { CascadeCount = 3, MaxDistance = 5f * scale });

        Assert.AreEqual(full.Length, small.Length);
        for (var i = 0; i < full.Length; ++i)
        {
            Assert.AreEqual(
                full[i].TexelWorldSize * scale,
                small[i].TexelWorldSize,
                full[i].TexelWorldSize * scale * 1e-3f,
                $"cascade {i} texel size should scale with the scene"
            );
        }
    }

    [TestMethod]
    public void FitCascades_ShortLightDirection_IsNormalized()
    {
        // The light direction carries the light node's world scale; a short one is still valid.
        var config = new ShadowMapConfig { CascadeCount = 2, MaxDistance = 30f };
        var camera = PerspectiveCamera(new Vector3(0, 5, 10), Vector3.Zero);
        var unit = Fit(camera, config);
        var shortDir = Fit(camera, config, LightDirection * 1e-4f);

        Assert.AreEqual(unit.Length, shortDir.Length);
        for (var i = 0; i < unit.Length; ++i)
        {
            Assert.AreEqual(unit[i].TexelWorldSize, shortDir[i].TexelWorldSize, 1e-5f, $"cascade {i}");
        }
    }

    [TestMethod]
    public void FitCascades_CasterBetweenLightAndSlice_IsInsideLightVolume()
    {
        var position = new Vector3(0, 2, 10);
        var config = new ShadowMapConfig { CascadeCount = 1, MaxDistance = 20f, CasterExtrusion = 50f };
        var cascades = Fit(PerspectiveCamera(position, Vector3.Zero), config);

        // A point well above the view (toward the light) that can shadow the visible ground.
        var caster = Vector3.Zero - LightDirection * 40f;
        AssertInsideLightVolumeDepth(cascades[0], caster);
    }

    private static void AssertInsideLightVolumeDepth(in ShadowCascade cascade, Vector3 point)
    {
        var clip = Vector4.Transform(new Vector4(point, 1f), cascade.ViewProjection);
        var z = clip.Z / clip.W;
        Assert.IsTrue(z >= 0f && z <= 1f, $"caster depth {z} outside [0, 1]: it would be clipped");
    }

    [TestMethod]
    public void FitCascades_LightDepth_IsReverseZ()
    {
        var position = new Vector3(0, 2, 10);
        var config = new ShadowMapConfig { CascadeCount = 1, MaxDistance = 20f };
        var cascades = Fit(PerspectiveCamera(position, Vector3.Zero), config);

        var nearLight = Vector4.Transform(new Vector4(-LightDirection * 5f, 1f), cascades[0].ViewProjection);
        var farLight = Vector4.Transform(new Vector4(LightDirection * 5f, 1f), cascades[0].ViewProjection);
        Assert.IsTrue(
            nearLight.Z / nearLight.W > farLight.Z / farLight.W,
            "Points closer to the light must have larger depth (reverse-Z)."
        );
    }

    [TestMethod]
    public void FitCascades_Orthographic_EachSliceIsInsideItsLightVolume()
    {
        var position = new Vector3(0, 10, 10);
        var config = new ShadowMapConfig { CascadeCount = 2, MaxDistance = 40f };
        var camera = OrthographicCamera(position, Vector3.Zero, width: 20f);
        var cascades = Fit(camera, config);

        Assert.AreEqual(2, cascades.Length);
        var forward = Vector3.Normalize(-position);
        var right = Vector3.Normalize(Vector3.Cross(forward, Vector3.UnitY));
        var up = Vector3.Cross(right, forward);
        var halfWidth = 10f;
        var halfHeight = 10f / Aspect;
        foreach (var cascade in cascades)
        {
            foreach (var d in new[] { cascade.SplitNear, cascade.SplitFar })
            {
                foreach (var sx in new[] { -1f, 1f })
                {
                    foreach (var sy in new[] { -1f, 1f })
                    {
                        var corner = position + forward * d + right * (sx * halfWidth) + up * (sy * halfHeight);
                        AssertInsideLightVolume(cascade, corner, $"ortho corner d={d}");
                    }
                }
            }
        }
    }

    [TestMethod]
    public void FitCascades_Stabilized_CameraRotation_KeepsCascadeSize()
    {
        var config = new ShadowMapConfig { CascadeCount = 3, MaxDistance = 50f };
        var position = new Vector3(0, 3, 0);
        var a = Fit(PerspectiveCamera(position, new Vector3(0, 3, -10)), config);
        var b = Fit(PerspectiveCamera(position, new Vector3(7, 1, -6)), config);

        for (var i = 0; i < a.Length; ++i)
        {
            Assert.AreEqual(a[i].TexelWorldSize, b[i].TexelWorldSize, 1e-6f, $"cascade {i} size changed with rotation");
            Assert.AreEqual(a[i].Projection, b[i].Projection, $"cascade {i} projection changed with rotation");
        }
    }

    [TestMethod]
    public void FitCascades_Stabilized_CameraTranslation_KeepsTexelGridAligned()
    {
        var config = new ShadowMapConfig { CascadeCount = 2, MaxDistance = 50f, Resolution = 1024 };
        var a = Fit(PerspectiveCamera(new Vector3(0, 3, 10), Vector3.Zero), config);
        var shift = new Vector3(0.0137f, 0f, 0.0071f);
        var b = Fit(PerspectiveCamera(new Vector3(0, 3, 10) + shift, shift), config);

        // A fixed world point must land at the same sub-texel offset in both frames; otherwise
        // shadow edges shimmer as the camera moves.
        var probe = new Vector3(1.23f, 0.5f, -2.1f);
        for (var i = 0; i < a.Length; ++i)
        {
            var fa = SubTexel(a[i], probe, config.TileResolution);
            var fb = SubTexel(b[i], probe, config.TileResolution);
            Assert.AreEqual(fa.X, fb.X, 1e-2f, $"cascade {i} x sub-texel offset changed");
            Assert.AreEqual(fa.Y, fb.Y, 1e-2f, $"cascade {i} y sub-texel offset changed");
        }
    }

    private static Vector2 SubTexel(in ShadowCascade cascade, Vector3 point, uint resolution)
    {
        var clip = Vector4.Transform(new Vector4(point, 1f), cascade.ViewProjection);
        var texel = new Vector2(clip.X / clip.W * 0.5f + 0.5f, clip.Y / clip.W * 0.5f + 0.5f) * resolution;
        static float Frac(float v) => v - MathF.Floor(v);
        return new Vector2(Frac(texel.X), Frac(texel.Y));
    }

    [TestMethod]
    public void FitCascades_StraightDownLight_UsesFallbackUpVector()
    {
        var config = new ShadowMapConfig { CascadeCount = 1, MaxDistance = 20f };
        var cascades = Fit(PerspectiveCamera(new Vector3(0, 5, 10), Vector3.Zero), config, -Vector3.UnitY);

        Assert.AreEqual(1, cascades.Length);
        Assert.IsTrue(float.IsFinite(cascades[0].ViewProjection.M11), "View must not degenerate when the light is parallel to +Y.");
    }

    [TestMethod]
    public void FitCascades_DegenerateLightDirection_ReturnsZero()
    {
        var config = new ShadowMapConfig();
        Assert.AreEqual(0, Fit(PerspectiveCamera(new Vector3(0, 5, 10), Vector3.Zero), config, Vector3.Zero).Length);
    }

    [TestMethod]
    public void UpdateCascades_StoresCascadesOnConfig_AndClearDeactivates()
    {
        var config = new ShadowMapConfig { CascadeCount = 2 };
        var count = config.UpdateCascades(PerspectiveCamera(new Vector3(0, 5, 10), Vector3.Zero), LightDirection);

        Assert.AreEqual(2, count);
        Assert.AreEqual(2, config.Cascades.Length);
        config.ClearCascades();
        Assert.AreEqual(0, config.ActiveCascadeCount);
        Assert.AreEqual(0, config.Cascades.Length);
    }

    [TestMethod]
    public void Config_ClampsCascadeCountAndResolution()
    {
        var config = new ShadowMapConfig { CascadeCount = 9, Resolution = 1, FilterSamples = 1000 };
        Assert.AreEqual(ShadowMapConfig.MaxCascades, config.CascadeCount);
        Assert.AreEqual(64u, config.Resolution);
        Assert.AreEqual(ShadowMapConfig.MaxFilterSamples, config.FilterSamples);
        config.FilterSamples = 0;
        Assert.AreEqual(1, config.FilterSamples);
        Assert.IsFalse(config.IsAtlasCurrent, "No atlas has been allocated yet.");
    }

    [TestMethod]
    [DataRow(1, 4096u, 8192u)]
    [DataRow(3, 4096u, 2730u)]
    [DataRow(4, 2048u, 2048u)]
    public void TileResolution_KeepsAtlasWithinDeviceLimit(int cascadeCount, uint resolution, uint expectedTile)
    {
        // A device limited to 8192: 3 x 4096 would need a 12288-wide atlas.
        var config = new ShadowMapConfig { CascadeCount = cascadeCount, Resolution = resolution };
        config.DeviceMaxImageDimension2D = 8192;
        Assert.AreEqual(Math.Min(resolution, expectedTile), config.TileResolution);
        Assert.IsTrue(config.TileResolution * (uint)cascadeCount <= 8192u);
    }

    [TestMethod]
    [DataRow(1, 8192u)]
    [DataRow(2, 8192u)]
    [DataRow(3, 5461u)]
    [DataRow(4, 4096u)]
    public void TileResolution_KeepsAtlasWithinMaxWidth(int cascadeCount, uint expectedTile)
    {
        var config = new ShadowMapConfig { CascadeCount = cascadeCount, Resolution = 8192 };
        Assert.AreEqual(8192u, config.Resolution, "The requested resolution is kept.");
        Assert.AreEqual(expectedTile, config.TileResolution);
        Assert.IsTrue(config.TileResolution * (uint)cascadeCount <= ShadowMapConfig.MaxAtlasWidth);
    }

    [TestMethod]
    public void IsAtlasCurrent_TracksTileResolution_WhenCascadeCountChanges()
    {
        // Allocated as ShadowMapNode does: TileResolution x CascadeCount.
        var config = new ShadowMapConfig { CascadeCount = 2, Resolution = 8192 };
        config.AllocatedResolution = config.TileResolution;
        config.AllocatedCascadeCount = config.CascadeCount;
        Assert.IsTrue(config.IsAtlasCurrent);

        // 4 cascades at 8192 need 4096 tiles: the 8192-tile atlas is stale even though Resolution is unchanged.
        config.CascadeCount = 4;
        Assert.IsFalse(config.IsAtlasCurrent);
        config.AllocatedResolution = config.TileResolution;
        config.AllocatedCascadeCount = config.CascadeCount;
        Assert.AreEqual(4096u, config.AllocatedResolution);
        Assert.IsTrue(config.IsAtlasCurrent);

        // A Resolution change that keeps the tile size does not reallocate.
        config.Resolution = 6000;
        Assert.IsTrue(config.IsAtlasCurrent);
    }

    [TestMethod]
    public void TileResolution_BelowLimit_EqualsResolution()
    {
        var config = new ShadowMapConfig { CascadeCount = 4, Resolution = 2048 };
        Assert.AreEqual(2048u, config.TileResolution);
    }

    [TestMethod]
    public void FitCascades_SnapsToTileResolution_WhenResolutionIsReduced()
    {
        // 8192 x 4 cascades exceeds the atlas width, so tiles are 4096: snapping must use that grid.
        var config = new ShadowMapConfig { CascadeCount = 4, MaxDistance = 50f, Resolution = 8192 };
        var cascades = Fit(PerspectiveCamera(new Vector3(0, 3, 10), Vector3.Zero), config);
        for (var i = 0; i < cascades.Length; ++i)
        {
            var radius = 2f / cascades[i].Projection.M11 * 0.5f;
            Assert.AreEqual(2f * radius / config.TileResolution, cascades[i].TexelWorldSize, 1e-4f * radius, $"cascade {i}");
        }
    }

    [TestMethod]
    public void ShadowConstants_LayoutMatchesStd430()
    {
        // 4 mat4 + 2 vec4 + 12 scalars; std430 requires a multiple of 16 bytes for the embedded struct.
        Assert.AreEqual(4u * 64u + 2u * 16u + 12u * 4u, Shaders.ShadowConstants.SizeInBytes);
        Assert.AreEqual(0u, Shaders.FPConstants.SizeInBytes % 16u);
    }
}
