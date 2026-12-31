namespace HelixToolkit.Nex.Rendering;

/// <summary>
/// One cascade of a directional cascaded shadow map: an orthographic, reverse-Z light view that covers
/// the camera view range <c>[SplitNear, SplitFar]</c>.
/// </summary>
/// <param name="View">World to light view (row-major).</param>
/// <param name="Projection">Light view to clip space (orthographic, reverse-Z).</param>
/// <param name="ViewProjection"><c>View * Projection</c>.</param>
/// <param name="SplitNear">Camera view distance where the cascade starts.</param>
/// <param name="SplitFar">Camera view distance where the cascade ends.</param>
/// <param name="TexelWorldSize">World-space size of one shadow-map texel.</param>
public readonly record struct ShadowCascade(
    Matrix4x4 View,
    Matrix4x4 Projection,
    Matrix4x4 ViewProjection,
    float SplitNear,
    float SplitFar,
    float TexelWorldSize
);

/// <summary>
/// Fits directional-light shadow cascades to a camera.
/// </summary>
public static class CascadedShadowMaps
{
    private const float Epsilon = 1e-6f;

    /// <summary>
    /// Splits the camera view range into cascades and fits an orthographic light view to each.
    /// <para>
    /// Each cascade bounds the camera frustum slice with a sphere, so its size does not change as the
    /// camera turns. With <see cref="ShadowMapConfig.StabilizeCascades"/>, the radius is rounded and the
    /// light-space center snapped to whole texels, so shadow edges do not shimmer as the camera moves;
    /// a one-texel margin keeps the slice inside the cascade after snapping.
    /// The light view starts <see cref="ShadowMapConfig.CasterExtrusion"/> before the sphere so casters
    /// between the light and the slice are captured.
    /// </para>
    /// </summary>
    /// <param name="camera">The camera (row-major, reverse-Z, perspective or orthographic).</param>
    /// <param name="lightDirection">The direction the light travels, in world space.</param>
    /// <param name="config">The shadow settings.</param>
    /// <param name="cascades">Receives the cascades. Must hold at least <see cref="ShadowMapConfig.CascadeCount"/> items to fit them all.</param>
    /// <returns>The number of cascades written. 0 if the light direction is degenerate or the camera range is empty.</returns>
    public static int FitCascades(
        in CameraParams camera,
        Vector3 lightDirection,
        ShadowMapConfig config,
        Span<ShadowCascade> cascades
    )
    {
        ArgumentNullException.ThrowIfNull(config);
        var lengthSq = lightDirection.LengthSquared();
        // Only reject a zero or non-finite direction: the light direction carries the light node's
        // world scale, so a small but valid direction must still be normalized, not dropped.
        if (!float.IsFinite(lengthSq) || !(lengthSq > 0f))
        {
            return 0;
        }
        var dir = lightDirection / MathF.Sqrt(lengthSq);
        var count = Math.Min(Math.Clamp(config.CascadeCount, 1, ShadowMapConfig.MaxCascades), cascades.Length);
        if (count == 0)
        {
            return 0;
        }

        Span<Vector3> nearCorners = stackalloc Vector3[4];
        if (!TryGetNearPlaneCorners(camera.InvProjection, nearCorners))
        {
            return 0;
        }
        var orthographic = IsOrthographic(camera.Projection);
        // Distance of the near plane along the view direction (view space looks down -Z).
        var near = -nearCorners[0].Z;
        if (!orthographic && near <= Epsilon)
        {
            return 0;
        }
        var far = config.MaxDistance;
        if (float.IsFinite(camera.FarPlane) && camera.FarPlane > near)
        {
            far = MathF.Min(far, camera.FarPlane);
        }
        // Written negated so a NaN MaxDistance or far plane also bails out (far <= near is false for NaN).
        if (!(far > near + Epsilon))
        {
            return 0;
        }

        var resolution = (float)config.TileResolution;
        var lambda = Math.Clamp(config.SplitLambda, 0f, 1f);
        var extrusion = config.CasterExtrusion > 0 ? config.CasterExtrusion : config.MaxDistance;
        var up = MathF.Abs(dir.Y) > 0.99f ? Vector3.UnitZ : Vector3.UnitY;
        // Rotation-only light view, used to snap cascade centers to the texel grid.
        var lightRotation = Matrix4x4.CreateLookAt(Vector3.Zero, dir, up);
        var inverseLightRotation = Matrix4x4.Transpose(lightRotation);

        Span<Vector3> corners = stackalloc Vector3[8];
        var sliceNear = near;
        for (var i = 0; i < count; ++i)
        {
            var sliceFar = i == count - 1 ? far : GetSplitDistance(near, far, i + 1, count, lambda);
            GetSliceCorners(nearCorners, near, sliceNear, sliceFar, orthographic, camera.InvView, corners);

            var center = Vector3.Zero;
            foreach (var corner in corners)
            {
                center += corner;
            }
            center /= corners.Length;
            var radius = 0f;
            foreach (var corner in corners)
            {
                radius = MathF.Max(radius, Vector3.Distance(corner, center));
            }
            radius = MathF.Max(radius, Epsilon);

            if (config.StabilizeCascades)
            {
                // Quantize the radius so floating-point noise does not change the texel size. The step
                // is 1/16 of the radius' power of two, so it scales with the scene: a fixed step would
                // inflate small cascades. It only changes when the radius crosses a power of two.
                var step = MathF.Pow(2f, MathF.Floor(MathF.Log2(radius)) - 4f);
                radius = MathF.Ceiling(radius / step) * step;
            }
            // Snapping moves the center by up to one texel per axis, so the light-space square gets a
            // one-texel margin on each side: half extent r + t with texel t = 2(r + t) / resolution.
            // The slice then stays inside the cascade after snapping.
            var texelSize = 2f * radius / (resolution - 2f);
            var halfExtent = radius + texelSize;
            if (config.StabilizeCascades)
            {
                var lightSpaceCenter = Vector3.Transform(center, lightRotation);
                lightSpaceCenter.X = MathF.Floor(lightSpaceCenter.X / texelSize) * texelSize;
                lightSpaceCenter.Y = MathF.Floor(lightSpaceCenter.Y / texelSize) * texelSize;
                center = Vector3.Transform(lightSpaceCenter, inverseLightRotation);
            }

            var eye = center - dir * (radius + extrusion);
            var view = Matrix4x4.CreateLookAt(eye, center, up);
            // Depth is not snapped, so the depth range keeps the sphere radius.
            var projection = MatrixHelper.OrthoRHReverseZ(
                2f * halfExtent,
                2f * halfExtent,
                0f,
                2f * radius + extrusion
            );
            cascades[i] = new ShadowCascade(
                view,
                projection,
                view * projection,
                sliceNear,
                sliceFar,
                texelSize
            );
            sliceNear = sliceFar;
        }
        return count;
    }

    /// <summary>
    /// Gets the far distance of split <paramref name="index"/> (1-based) of <paramref name="count"/>,
    /// blending uniform and logarithmic splits by <paramref name="lambda"/>.
    /// </summary>
    public static float GetSplitDistance(float near, float far, int index, int count, float lambda)
    {
        var t = (float)index / count;
        var uniform = near + (far - near) * t;
        // Logarithmic splits need a positive near distance (orthographic cameras may have near <= 0).
        var logarithmic = near > Epsilon ? near * MathF.Pow(far / near, t) : uniform;
        return uniform + (logarithmic - uniform) * lambda;
    }

    private static bool IsOrthographic(in Matrix4x4 projection)
    {
        // Row-major RH perspective has M34 = -1 and M44 = 0; orthographic has M34 = 0 and M44 = 1.
        return MathF.Abs(projection.M34) < Epsilon && MathF.Abs(projection.M44 - 1f) < Epsilon;
    }

    /// <summary>
    /// Unprojects the four NDC corners of the near plane (z = 1 with reverse-Z) into view space.
    /// </summary>
    private static bool TryGetNearPlaneCorners(in Matrix4x4 inverseProjection, Span<Vector3> corners)
    {
        ReadOnlySpan<Vector2> ndc = [new(-1, -1), new(1, -1), new(1, 1), new(-1, 1)];
        for (var i = 0; i < 4; ++i)
        {
            var v = Vector4.Transform(new Vector4(ndc[i].X, ndc[i].Y, 1f, 1f), inverseProjection);
            if (MathF.Abs(v.W) < Epsilon)
            {
                return false;
            }
            corners[i] = new Vector3(v.X, v.Y, v.Z) / v.W;
            if (!float.IsFinite(corners[i].X) || !float.IsFinite(corners[i].Y) || !float.IsFinite(corners[i].Z))
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// Gets the eight world-space corners of the camera frustum between two view distances.
    /// </summary>
    private static void GetSliceCorners(
        ReadOnlySpan<Vector3> nearCorners,
        float near,
        float sliceNear,
        float sliceFar,
        bool orthographic,
        in Matrix4x4 inverseView,
        Span<Vector3> corners
    )
    {
        for (var i = 0; i < 4; ++i)
        {
            var c = nearCorners[i];
            Vector3 a;
            Vector3 b;
            if (orthographic)
            {
                // Parallel rays: only the depth changes.
                a = new Vector3(c.X, c.Y, -sliceNear);
                b = new Vector3(c.X, c.Y, -sliceFar);
            }
            else
            {
                // Rays through the origin: scale the near-plane corner to the slice distance.
                a = c * (sliceNear / near);
                b = c * (sliceFar / near);
            }
            corners[i] = Vector3.Transform(a, inverseView);
            corners[i + 4] = Vector3.Transform(b, inverseView);
        }
    }
}
