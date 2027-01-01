using System.Runtime.InteropServices;

namespace HelixToolkit.Nex.Rendering;

public readonly record struct DrawRange(uint Start, uint Count)
{
    public readonly bool Empty => Count == 0;

    public readonly uint End => Start + Count;

    public static readonly DrawRange Zero = new(0, 0);
}

[StructLayout(LayoutKind.Sequential, Pack = 4)]
public readonly struct CameraParams(
    Matrix4x4 view,
    Matrix4x4 projection,
    Matrix4x4 invView,
    Matrix4x4 invProjection,
    Vector3 position,
    Vector3 target,
    Vector3 up,
    float nearPlane,
    float farPlane
) : IEquatable<CameraParams>
{
    public readonly Matrix4x4 View = view;
    public readonly Matrix4x4 Projection = projection;
    public readonly Matrix4x4 InvView = invView;
    public readonly Matrix4x4 InvProjection = invProjection;
    public readonly Matrix4x4 ViewProjection = view * projection;
    public readonly Matrix4x4 InvViewProjection = invProjection * invView;
    public readonly Vector3 Position = position;
    public readonly float NearPlane = nearPlane;
    public readonly Vector3 Target = target;
    public readonly float FarPlane = farPlane;
    public readonly Vector3 Up = up;

    public readonly bool IsIdentity => Equals(Identity);

    public readonly bool Equals(CameraParams other)
    {
        return View.Equals(other.View)
            && Projection.Equals(other.Projection)
            && InvView.Equals(other.InvView)
            && InvProjection.Equals(other.InvProjection)
            && Position.Equals(other.Position)
            && Target.Equals(other.Target)
            && Up.Equals(other.Up)
            && NearPlane == other.NearPlane
            && FarPlane == other.FarPlane;
    }

    public override readonly bool Equals(object? obj) => obj is CameraParams other && Equals(other);

    public override readonly int GetHashCode()
    {
        HashCode hash = new();
        hash.Add(View);
        hash.Add(Projection);
        hash.Add(InvView);
        hash.Add(InvProjection);
        hash.Add(Position);
        hash.Add(Target);
        hash.Add(Up);
        hash.Add(NearPlane);
        hash.Add(FarPlane);
        return hash.ToHashCode();
    }

    public static readonly CameraParams Identity = new(
        Matrix4x4.Identity,
        Matrix4x4.Identity,
        Matrix4x4.Identity,
        Matrix4x4.Identity,
        Vector3.Zero,
        Vector3.Zero,
        Vector3.UnitY,
        0,
        0
    );
};

public sealed class RenderParams
{
    public Color4 BackgroundColor = Color.Black;
    public bool EnableLightCulling = true;
    public bool EnableGammaCorrection = false;
    public bool EnableGlobalWireframe = false;
    public Color4 GlobalWireframeColor = Color.Gray;
    public static bool LogFPSInDebug { get; set; } = false;
}

/// <summary>
/// Configuration settings for the picking system that control how picking interacts with different types of geometry in the scene.
/// </summary>
public sealed class PickingConfig
{
    /// <summary>
    /// When enabled, allows picking to "pass through" transparent meshes,
    /// meaning that clicks on transparent areas of the mesh will not register as hits,
    /// allowing objects behind them to be selected instead.
    /// This is useful for improving the user experience when interacting with scenes that contain transparent materials,
    /// as it prevents accidental selection of transparent geometry when the user intends to select something behind it.
    /// </summary>
    public bool EnableTransparentMeshPickThrough = false;

    /// <summary>
    /// When enabled, allows picking to "pass through" point clouds,
    /// meaning that clicks on points will not register as hits,
    /// allowing objects behind them to be selected instead.
    /// </summary>
    public bool EnablePointCloudPickThrough = false;

    /// <summary>
    /// When enabled, allows picking to "pass through" lines,
    /// meaning that clicks on lines will not register as hits,
    /// allowing objects behind them to be selected instead.
    /// </summary>
    public bool EnableLinePickThrough = false;

    /// <summary>
    /// When enabled, allows picking to "pass through" billboards,
    /// meaning that clicks on billboards will not register as hits,
    /// allowing objects behind them to be selected instead.
    /// </summary>
    public bool EnableBillboardPickThrough = false;

    /// <summary>
    /// Determines whether picking should be allowed to pass through geometry based on the specified draw stream type and variants.
    /// </summary>
    /// <param name="type">The type of the draw stream.</param>
    /// <param name="variant">The variants of the draw stream.</param>
    /// <returns>True if picking should pass through the geometry; otherwise, false.</returns>
    /// <remarks>Opaque geometry is never pick-through.</remarks>
    public bool IsPickThroughEnabled(DrawStreamType type, DrawStreamVariants variant)
    {
        if (variant.HasAllFlags(DrawStreamVariants.Hitable))
        {
            return false;
        }
        return type switch
        {
            DrawStreamType.Opaque => false,
            DrawStreamType.Transparent => EnableTransparentMeshPickThrough,
            DrawStreamType.Line => EnableLinePickThrough,
            DrawStreamType.Point => EnablePointCloudPickThrough,
            DrawStreamType.Billboard => EnableBillboardPickThrough,
            _ => false,
        };
    }

    /// <summary>
    /// Enables or disables pick-through behavior for all geometry types at once.
    /// </summary>
    /// <param name="enabled">True to enable pick-through for all geometry types; false to disable.</param>
    public void SetAllPickThrough(bool enabled)
    {
        EnableTransparentMeshPickThrough = enabled;
        EnablePointCloudPickThrough = enabled;
        EnableLinePickThrough = enabled;
        EnableBillboardPickThrough = enabled;
    }
}

public sealed class RenderContext(IServiceProvider services) : Initializable
{
    private static readonly ILogger _logger = LogManager.Create<RenderContext>();

    private static readonly Size DefaultWindowSize = new(1, 1);

    internal readonly PickingContext PickingContext = new(services.GetRequiredService<IContext>());

    /// <summary>
    /// Whether the last <see cref="Renderer.Render"/> recorded nothing, so that the textures of this viewport still
    /// show an earlier frame.
    /// </summary>
    internal bool IsFrameSkipped { get; set; }

    public readonly IContext Context = services.GetRequiredService<IContext>();

    public readonly ForwardPlusLightCulling.Config FPLightConfig = ForwardPlusLightCulling
        .Config
        .Default;

    public readonly struct UseExternalPipelineScope : IDisposable
    {
        private readonly RenderContext _context;

        public UseExternalPipelineScope(RenderContext context)
        {
            _context = context;
            _context.UseExternalPipeline = true;
        }

        public void Dispose()
        {
            _context.UseExternalPipeline = false;
        }
    }

    public IRenderDataProvider? Data { set; get; }

    /// <summary>
    /// Gets or sets the resource set that holds GPU resources (textures and buffers)
    /// for the current render graph execution. The resource set is owned by the
    /// <see cref="RenderContext"/> and disposed when the context is torn down.
    /// </summary>
    public RenderGraphResourceSet ResourceSet { get; } = new();

    /// <summary>
    /// Render parameters including background color and other settings.
    /// </summary>
    public RenderParams RenderParams { get; } = new();

    /// <summary>
    /// Picking configuration that controls the behavior of the picking system,
    /// such as whether to allow picking through certain types of geometry (opaque meshes, transparent meshes, point clouds, lines, billboards, etc.).
    /// Adjust these settings to enable or disable pick-through behavior for different geometry types in the scene.
    /// </summary>
    public PickingConfig PickingConfig { get; } = new();

    /// <summary>
    /// Environment-map (skybox) configuration. Assign a cubemap texture to
    /// <see cref="EnvironmentMapConfig.Texture"/> to have <see cref="RenderNodes.EnvironmentMapNode"/>
    /// draw an HDR environment background behind the scene. See <see cref="EnvironmentMapConfig"/>
    /// for intensity, rotation and blur controls.
    /// </summary>
    public EnvironmentMapConfig EnvironmentMap { get; } = new();

    /// <summary>
    /// Dynamic sky atmosphere configuration. Set <see cref="SkyAtmosphereConfig.Enabled"/> to have
    /// <see cref="RenderNodes.SkyAtmosphereNode"/> draw a raymarched sky in place of the environment
    /// map background and to apply aerial perspective and sun tinting in the PBR shaders.
    /// </summary>
    public SkyAtmosphereConfig SkyAtmosphere { get; } = new();

    /// <summary>
    /// Cascaded shadow map configuration of this viewport. Shadows render while a
    /// <see cref="RenderNodes.ShadowMapNode"/> is in the pipeline, <see cref="ShadowMapConfig.Enabled"/>
    /// is set and the directional light <see cref="ShadowMapConfig.LightIndex"/> exists.
    /// </summary>
    public ShadowMapConfig ShadowMap { get; } = new();

    /// <summary>
    /// Clip planes of this viewport, see <see cref="CrossSectionConfig.SetPlanes"/>. The cut surfaces are
    /// filled while a <see cref="RenderNodes.CrossSectionCapNode"/> is in the pipeline.
    /// </summary>
    public CrossSectionConfig CrossSection { get; } = new();

    private Size _windowSize = DefaultWindowSize;

    public Size WindowSize
    {
        set
        {
            if (_windowSize != value)
            {
                _windowSize = value;
                if (value.Width <= 0 || value.Height <= 0)
                {
                    _logger.LogWarning(
                        "Invalid window size set: {Width}x{Height}. Window size must be positive. Defaulting to {DefaultWidth}x{DefaultHeight}.",
                        value.Width,
                        value.Height,
                        DefaultWindowSize.Width,
                        DefaultWindowSize.Height
                    );
                    _windowSize = DefaultWindowSize;
                }
                _logger.LogInformation(
                    "Window size changed: {Width}x{Height}",
                    value.Width,
                    value.Height
                );
                TileCountX = Math.Max(
                    (WindowSize.Width + (int)FPLightConfig.TileSize - 1)
                        / (int)FPLightConfig.TileSize,
                    1
                );
                TileCountY = Math.Max(
                    (WindowSize.Height + (int)FPLightConfig.TileSize - 1)
                        / (int)FPLightConfig.TileSize,
                    1
                );
            }
        }
        get => _windowSize;
    }

    public int TileCountX { private set; get; } = 1;

    public int TileCountY { private set; get; } = 1;

    public float DpiScale { set; get; } = 1;

    private CameraParams _cameraParams = CameraParams.Identity;

    /// <summary>
    /// Gets the engine frame index of the last completed render of this viewport. While the render graph
    /// runs, it still has the value of the previous render. Use <see cref="Frame"/> to identify the
    /// current frame.
    /// </summary>
    public uint FrameIndex { internal set; get; } = 0;

    /// <summary>
    /// Gets the displayed frame that this viewport renders. The engine sets it before the render graph
    /// runs. To run work once per frame and world, use <see cref="IRenderDataProvider.FrameId"/>.
    /// </summary>
    public FrameInfo Frame { get; internal set; }

    /// <summary>
    /// Gets the current camera parameters applied to the view.
    /// </summary>
    public CameraParams CameraParams
    {
        set
        {
            if (_cameraParams.Equals(value))
            {
                return;
            }
            _cameraParams = value;
            CameraFrustum = BoundingFrustum.FromViewProjectInversedZ(CameraParams.ViewProjection);
        }
        get => _cameraParams;
    }

    /// <summary>
    /// Gets the bounding frustum that defines the visible region of the camera or view.
    /// </summary>
    /// <remarks>The bounding frustum is typically used for view frustum culling and intersection tests in 3D
    /// graphics applications. The value is updated automatically based on the camera's position and
    /// orientation.</remarks>
    public BoundingFrustum CameraFrustum { get; private set; }

    /// <summary>
    /// Gets the pointer ring used to provide recent pointer as ray in world space in shader.
    /// </summary>
    public PointerRing PointerRing = new()
    {
        Enabled = 0,
        Color = Color.Yellow.ToColor3(),
        ColorMix = 0.8f,
        OuterDistThreshold = 1f,
        InnerDistThreshold = 0.8f,
    };

    /// <summary>
    /// Current mouse pointer position in screen space (pixels), with (0,0) at the top-left corner of the window.
    /// Negative while the pointer is outside, and until <see cref="SetPointer(Vector2)"/> is called.
    /// </summary>
    public Vector2 Pointer { private set; get; } = new(-1, -1);

    /// <summary>
    /// Whether the current mouse pointer position is within the bounds of the window size. Returns true if the pointer is valid, false otherwise.
    /// </summary>
    public bool PointerValid =>
        Pointer.X >= 0
        && Pointer.Y >= 0
        && Pointer.X < WindowSize.Width
        && Pointer.Y < WindowSize.Height;

    /// <summary>
    /// Indicates whether the render context is currently using an external rendering pipeline.
    /// When set to true, the context will not perform its own rendering and will instead rely on an external pipeline to handle rendering tasks.
    /// This is useful for integrating with other rendering systems or frameworks that manage their own rendering flow.
    /// </summary>
    public bool UseExternalPipeline { get; private set; } = false;

    /// <summary>
    /// Gets or sets the final output texture handle that represents the rendered image after all rendering passes are completed.
    /// </summary>
    public TextureHandle FinalOutputTexture
    {
        set { ResourceSet.Textures[SystemBufferNames.FinalOutputTexture] = value; }
        get
        {
            if (
                ResourceSet?.TryGetTexture(SystemBufferNames.FinalOutputTexture, out var texture)
                == true
            )
            {
                return texture;
            }
            return TextureHandle.Null;
        }
    }

    public UseExternalPipelineScope EnableExternalPipelineScoped() => new(this);

    public RenderStatistics Statistics { get; } = new();

    public override string Name => nameof(RenderContext);

    /// <summary>
    /// Gets the elapsed time, in milliseconds, since the application started.
    /// </summary>
    /// <remarks>The value is calculated based on the system's high-resolution performance counter.</remarks>
    public ulong TimeMs => Time.GetMonoTimeMs();

    /// <summary>
    /// Gets the current Intermidiate Color Buffer texture handle, which is expected to be in R16G16B16A16_Float format.
    /// This texture is used for rendering the scene with high dynamic range (HDR) color precision.
    /// </summary>
    public TextureHandle TextureColorF16Current =>
        ResourceSet?.Textures[SystemBufferNames.TextureColorF16Target] ?? TextureHandle.Null;

    /// <summary>
    /// Initiates the rendering process for a new frame.
    /// </summary>
    /// <remarks>This method updates the rendering data and logs a warning if the update fails. Ensure that
    /// the <c>Data</c> object is properly initialized before calling this method.</remarks>
    /// <returns>
    /// <see langword="false"/> if the update failed. Nothing must be drawn then, since the data may refer to buffers
    /// that do not exist anymore.
    /// </returns>
    public bool BeginFrame()
    {
        Statistics.LogFPS = RenderParams.LogFPSInDebug;
        Statistics.BeginFrame();
        if (Data?.Update(Frame) == false)
        {
            _logger.LogWarning("Failed to update render data.");
            return false;
        }
        return true;
    }

    /// <summary>
    /// Marks the end of the current frame and updates the frame statistics.
    /// </summary>
    /// <remarks>This method should be called at the end of each frame to ensure that frame statistics are
    /// correctly updated. It is typically used in rendering loops or similar iterative processes.</remarks>
    public void EndFrame()
    {
        Statistics.EndFrame();
    }

    /// <summary>
    /// Updates the window size and recalculates camera parameters based on the specified provider.
    /// </summary>
    /// <remarks>Call this method when the window size changes to ensure camera parameters remain consistent
    /// with the display.</remarks>
    /// <param name="windowSize">The new size of the window, used to determine the aspect ratio for camera parameter calculation.</param>
    /// <param name="cameraParamsProvider">An object that provides camera parameters based on the current aspect ratio. Cannot be null.</param>
    public void Update(Size windowSize, ICameraParamsProvider cameraParamsProvider)
    {
        WindowSize = windowSize;
        CameraParams = cameraParamsProvider.ToCameraParams(
            (float)WindowSize.Width / WindowSize.Height
        );
    }

    /// <summary>
    /// Recalculates camera parameters based on the specified provider.
    /// </summary>
    /// <param name="cameraParamsProvider">An object that provides camera parameters based on the current aspect ratio. Cannot be null.</param>
    public void Update(ICameraParamsProvider cameraParamsProvider)
    {
        Update(WindowSize, cameraParamsProvider);
    }

    /// <summary>
    /// Set current mouse pointer position and calculate the corresponding picking ray in world space.
    /// Must be called after <see cref="Update"/> to ensure the camera parameters are up to date for correct ray calculation.
    /// If the pointer is outside the window bounds, set the pointer positions to negative values.
    /// </summary>
    /// <param name="x"></param>
    /// <param name="y"></param>
    public void SetPointer(float x, float y)
    {
        Pointer = new Vector2(x, y);
        if (!PointerValid)
        {
            PointerRing.RayDirection = Vector3.Zero;
            PointerRing.RayOrigin = Vector3.Zero;
            return;
        }
        if (this.TryUnProject(x, y, out var ray))
        {
            PointerRing.RayDirection = ray.Direction;
            PointerRing.RayOrigin = ray.Position;
        }
    }

    /// <summary>
    /// Set current mouse pointer position and calculate the corresponding picking ray in world space.
    /// Must be called after <see cref="Update"/> to ensure the camera parameters are up to date for correct ray calculation.
    /// If the pointer is outside the window bounds, set the pointer positions to negative values.
    /// </summary>
    /// <param name="pos"></param>
    public void SetPointer(Vector2 pos)
    {
        SetPointer(pos.X, pos.Y);
    }

    protected override ResultCode OnInitializing()
    {
        return ResultCode.Ok;
    }

    protected override ResultCode OnTearingDown()
    {
        ResourceSet.Dispose();
        return ResultCode.Ok;
    }

    /// <summary>
    /// Swap the current intermediate color buffer with the alternate buffer.
    /// This is used to implement ping-pong rendering techniques,
    /// where the output of one rendering pass is used as the input for the next pass without needing to copy data between textures.
    /// The method checks the current target buffer and switches to the other one accordingly.
    /// If the current target buffer is null, a warning is logged and no action is taken.
    /// </summary>
    public void SwapIntermediateBuffers()
    {
        var temp = ResourceSet.Textures[SystemBufferNames.TextureColorF16Target];
        if (temp == TextureHandle.Null)
        {
            _logger.LogWarning("Current intermediate buffer is null. Cannot swap buffers.");
            return;
        }
        if (temp == ResourceSet.Textures[SystemBufferNames.TextureColorF16A])
        {
            ResourceSet.Textures[SystemBufferNames.TextureColorF16Target] = ResourceSet.Textures[
                SystemBufferNames.TextureColorF16B
            ];
        }
        else
        {
            ResourceSet.Textures[SystemBufferNames.TextureColorF16Target] = ResourceSet.Textures[
                SystemBufferNames.TextureColorF16A
            ];
        }
    }

    /// <summary>
    /// Sentinel value returned by <see cref="SendPicking"/> when the current frame's picking
    /// capacity (<see cref="GraphicsSettings.MaxRequestsPerFrame"/>) has been exhausted and the
    /// request could not be accepted. Callers and tests can compare a returned Request Id against
    /// this constant to detect the overflow case, since the underlying
    /// <see cref="PickingContext"/> is internal.
    /// </summary>
    public const uint InvalidPickingRequestId = PickingContext.InvalidRequestId;

    public uint SendPicking(Vector2 screenPos)
    {
        return PickingContext.SetPendingSubmit(screenPos);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            PickingContext.Dispose();
        }
        base.Dispose(disposing);
    }
}
