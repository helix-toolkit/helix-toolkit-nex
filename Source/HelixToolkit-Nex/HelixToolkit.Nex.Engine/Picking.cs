namespace HelixToolkit.Nex.Engine;

public enum PickedGeometryType
{
    None,
    Mesh,
    Point,
    Line,
    Billboard,

    /// <summary>
    /// The filled cut surface of a mesh, see <see cref="CrossSectionConfig"/>.
    /// </summary>
    CrossSectionCap,
}

public readonly struct PickingResponse
{
    public readonly bool Success => Data != 0;
    public RenderContext Context { get; init; }
    public Vector2 Coord { get; init; }
    public ulong Data { get; init; }
    public uint RequestId { get; init; }

    public readonly bool TryGetPickingResult(out PickingResult result)
    {
        result = default;
        if (!Success || !Context.TryGetPickFromId(Coord, Data, out result))
        {
            return false;
        }
        return true;
    }
}

public readonly struct PickingResult
{
    public Entity Entity { get; init; }
    public uint InstanceId { get; init; }
    public uint PrimitiveId { get; init; }
    public PickedGeometryType PickGeometryType { get; init; }
    public Vector3 WorldPosition { get; init; }
    public Ray Ray { get; init; }
}

public static class GpuPicking
{
    private static readonly ILogger _logger = LogManager.Create("GpuPicking");

    /// <summary>
    /// Attempts to retrieve mesh picking information at the specified pixel coordinates from the given texture.
    /// This method directly samples the provided mesh ID texture, which will stall the CPU until the GPU has completed rendering and the texture data is available.
    /// Use this method for low-frequency picking operations where up-to-date information is required, and consider caching results for repeated picks at the same coordinates to minimize performance impact.
    /// </summary>
    /// <remarks>If the specified coordinates are outside the bounds of the texture, the method returns <see
    /// langword="false"/> and all output parameters are set to zero. Output identifiers are only valid if the method
    /// returns <see langword="true"/>.</remarks>
    /// <param name="context">The context used to perform the texture download operation.</param>
    /// <param name="meshIdTexture">The texture containing mesh identification data to sample from.</param>
    /// <param name="textureWidth">The width of the mesh ID texture, in pixels.</param>
    /// <param name="textureHeight">The height of the mesh ID texture, in pixels.</param>
    /// <param name="x">The x-coordinate of the pixel to sample, in texture space. Must be greater than or equal to 0 and less than
    /// <paramref name="textureWidth"/>.</param>
    /// <param name="y">The y-coordinate of the pixel to sample, in texture space. Must be greater than or equal to 0 and less than
    /// <paramref name="textureHeight"/>.</param>
    /// <param name="worldId">When this method returns, contains the world identifier at the specified pixel, if the operation succeeds;
    /// otherwise, zero.</param>
    /// <param name="entityId">When this method returns, contains the entity identifier at the specified pixel, if the operation succeeds;
    /// otherwise, zero.</param>
    /// <param name="instanceId">When this method returns, contains the instance identifier at the specified pixel, if the operation succeeds;
    /// otherwise, zero.</param>
    /// <param name="primitiveId">When this method returns, contains the primitive identifier at the specified pixel, if the operation succeeds;
    /// otherwise, zero.</param>
    /// <returns><see langword="true"/> if picking information was successfully retrieved and valid identifiers were found;
    /// otherwise, <see langword="false"/>.</returns>
    public static bool TryPickRaw(
        this IContext context,
        TextureHandle meshIdTexture,
        uint textureWidth,
        uint textureHeight,
        int x,
        int y,
        out uint worldId,
        out uint entityId,
        out uint instanceId,
        out uint primitiveId
    )
    {
        worldId = 0;
        entityId = 0;
        instanceId = 0;
        primitiveId = 0;
        if (x < 0 || y < 0 || x >= textureWidth || y >= textureHeight)
        {
            return false;
        }
        unsafe
        {
            var data = stackalloc uint[2];
            var ret = context
                .Download(
                    meshIdTexture,
                    new TextureRangeDesc()
                    {
                        Dimensions = new Dimensions(1, 1, 1),
                        Offset = new Offset3D(x, y),
                    },
                    (nint)data,
                    sizeof(ulong)
                )
                .CheckResult();
            if (ret == ResultCode.Ok)
            {
                Utils.UnpackMeshInfo(
                    data[0],
                    data[1],
                    out worldId,
                    out entityId,
                    out instanceId,
                    out primitiveId
                );
                return worldId > 0 && entityId > 0;
            }
        }

        return false;
    }

    /// <summary>
    /// Attempts to retrieve picking information for a specified screen coordinate from the current render context.
    /// This method directly samples the provided mesh ID texture, which will stall the CPU until the GPU has completed rendering and the texture data is available.
    /// Use this method for low-frequency picking operations where up-to-date information is required, and consider caching results for repeated picks at the same coordinates to minimize performance impact.
    /// </summary>
    /// <remarks>This method returns false if the picking texture is unavailable or empty. Output parameters
    /// are set to zero if picking fails.</remarks>
    /// <param name="context">The render context containing the resources and state used for picking.</param>
    /// <param name="x">The x-coordinate, in pixels, of the screen position to pick.</param>
    /// <param name="y">The y-coordinate, in pixels, of the screen position to pick.</param>
    /// <param name="worldId">When this method returns, contains the identifier of the world at the specified coordinate, if picking succeeds;
    /// otherwise, zero.</param>
    /// <param name="entityId">When this method returns, contains the identifier of the entity at the specified coordinate, if picking
    /// succeeds; otherwise, zero.</param>
    /// <param name="instanceId">When this method returns, contains the identifier of the instance at the specified coordinate, if picking
    /// succeeds; otherwise, zero.</param>
    /// <param name="primitiveId">When this method returns, contains the identifier of the primitive at the specified coordinate, if picking
    /// succeeds; otherwise, zero.</param>
    /// <returns>true if picking information was successfully retrieved for the specified coordinate; otherwise, false.</returns>
    public static bool TryPickRaw(
        this RenderContext context,
        int x,
        int y,
        out uint worldId,
        out uint entityId,
        out uint instanceId,
        out uint primitiveId
    )
    {
        worldId = 0;
        entityId = 0;
        instanceId = 0;
        primitiveId = 0;
        if (
            !context.ResourceSet.Textures.TryGetValue(
                SystemBufferNames.TextureEntityId,
                out var texture
            ) || texture.Empty
        )
        {
            return false;
        }
        var dimem = context.Context.GetDimensions(texture);
        return TryPickRaw(
            context.Context,
            texture,
            dimem.Width,
            dimem.Height,
            x,
            y,
            out worldId,
            out entityId,
            out instanceId,
            out primitiveId
        );
    }

    /// <summary>
    /// Attempts to perform a picking operation at the specified screen coordinates and returns the result if
    /// successful.
    /// This method directly samples the provided mesh ID texture, which will stall the CPU until the GPU has completed rendering and the texture data is available.
    /// Use this method for low-frequency picking operations where up-to-date information is required, and consider caching results for repeated picks at the same coordinates to minimize performance impact.
    /// </summary>
    /// <param name="context">The render context in which the picking operation is performed. Cannot be null.</param>
    /// <param name="x">The x-coordinate, in screen space, where the picking operation is attempted.</param>
    /// <param name="y">The y-coordinate, in screen space, where the picking operation is attempted.</param>
    /// <returns>A <see cref="PickingResult"/> containing the details of the picked object if the operation succeeds; otherwise,
    /// <see langword="null"/>.</returns>
    public static PickingResult? Pick(this RenderContext context, int x, int y)
    {
        if (context.TryPick(x, y, out var result))
        {
            return result;
        }
        return null;
    }

    /// <summary>
    /// Attempts to identify and retrieve picking information for a rendered entity at the specified screen coordinates.
    /// This method directly samples the provided mesh ID texture, which will stall the CPU until the GPU has completed rendering and the texture data is available.
    /// Use this method for low-frequency picking operations where up-to-date information is required, and consider caching results for repeated picks at the same coordinates to minimize performance impact.
    /// </summary>
    /// <remarks>This method does not throw exceptions for missing entities or invalid coordinates; it returns
    /// false if picking fails for any reason. The contents of the result parameter are only valid if the method returns
    /// true.</remarks>
    /// <param name="context">The rendering context in which the picking operation is performed. Cannot be null.</param>
    /// <param name="x">The x-coordinate, in screen space, of the point to pick.</param>
    /// <param name="y">The y-coordinate, in screen space, of the point to pick.</param>
    /// <param name="result">When this method returns, contains the picking result data if the operation succeeds; otherwise, its contents
    /// are undefined. Must not be null.</param>
    /// <returns>true if an entity was successfully picked at the specified coordinates; otherwise, false.</returns>
    public static bool TryPick(this RenderContext context, int x, int y, out PickingResult result)
    {
        result = default;
        if (
            !TryPickRaw(
                context,
                x,
                y,
                out var worldId,
                out var entityId,
                out var instanceId,
                out var primitiveId
            )
        )
        {
            return false;
        }
        var world = World.GetWorldById((int)worldId);
        if (world is null)
        {
            _logger.LogWarning("Picking failed: world with ID {WorldId} not found", worldId);
            return false;
        }
        var entity = world.GetEntity((int)entityId);
        if (!context.TryUnProject(x, y, out var ray))
        {
            _logger.LogWarning(
                "Picking failed: unable to unproject screen coordinates ({X}, {Y}) to a ray",
                x,
                y
            );
            return false;
        }

        if (
            !TryGetCapPosition(context, primitiveId, ray, out var worldPosition, out var pickedType)
            && !entity.TryGetPickPosition(
                instanceId,
                primitiveId,
                ray,
                out worldPosition,
                out pickedType
            )
        )
        {
            _logger.LogWarning(
                "Picking failed: unable to retrieve pick position for entity ID {EntityId} at primitive ID {PrimitiveId} and instance ID {InstanceId}",
                entityId,
                primitiveId,
                instanceId
            );
            return false;
        }
        result = new()
        {
            Entity = entity,
            PrimitiveId = primitiveId,
            InstanceId = instanceId,
            WorldPosition = worldPosition,
            PickGeometryType = pickedType,
            Ray = ray,
        };
        return true;
    }

    /// <summary>
    /// Attempts to identify and retrieve picking information for a rendered entity at the specified screen coordinates.
    /// </summary>
    /// <param name="context">The rendering context in which the picking operation is performed. Cannot be null.</param>
    /// <param name="coord">The screen coordinates of the point to pick.</param>
    /// <param name="data">The pre-encoded picking data.</param>
    /// <param name="result">When this method returns, contains the picking result data if the operation succeeds; otherwise, its contents
    /// are undefined. Must not be null.</param>
    /// <returns>true if an entity was successfully picked at the specified coordinates; otherwise, false.</returns>
    public static bool TryGetPickFromId(
        this RenderContext context,
        Vector2 coord,
        ulong data,
        out PickingResult result
    )
    {
        if (coord.X < 0 || coord.Y < 0)
        {
            result = default;
            return false;
        }
        return TryGetPickFromId(context, (int)coord.X, (int)coord.Y, data, out result);
    }

    /// <summary>
    /// Attempts to identify and retrieve picking information for a rendered entity at the specified screen coordinates.
    /// </summary>
    /// <remarks>This method does not throw exceptions for missing entities or invalid coordinates; it returns
    /// false if picking fails for any reason. The contents of the result parameter are only valid if the method returns
    /// true.</remarks>
    /// <param name="context">The rendering context in which the picking operation is performed. Cannot be null.</param>
    /// <param name="x">The x-coordinate, in screen space, of the point to pick.</param>
    /// <param name="y">The y-coordinate, in screen space, of the point to pick.</param>
    /// <param name="data">The pre-encoded picking data.</param>
    /// <param name="result">When this method returns, contains the picking result data if the operation succeeds; otherwise, its contents
    /// are undefined. Must not be null.</param>
    /// <returns>true if an entity was successfully picked at the specified coordinates; otherwise, false.</returns>
    public static bool TryGetPickFromId(
        this RenderContext context,
        int x,
        int y,
        ulong data,
        out PickingResult result
    )
    {
        result = default;
        if (data == 0)
        {
            return false;
        }
        Utils.UnpackMeshInfo(
            data,
            out var worldId,
            out var entityId,
            out var instanceId,
            out var primitiveId
        );
        if (worldId == 0 || entityId == 0)
        {
            return false;
        }
        var world = World.GetWorldById((int)worldId);
        if (world is null)
        {
            _logger.LogWarning("Picking failed: world with ID {WorldId} not found", worldId);
            return false;
        }
        var entity = world.GetEntity((int)entityId);
        if (!context.TryUnProject(x, y, out var ray))
        {
            _logger.LogWarning(
                "Picking failed: unable to unproject screen coordinates ({X}, {Y}) to a ray",
                x,
                y
            );
            return false;
        }

        if (
            !TryGetCapPosition(context, primitiveId, ray, out var worldPosition, out var pickedType)
            && !entity.TryGetPickPosition(
                instanceId,
                primitiveId,
                ray,
                out worldPosition,
                out pickedType
            )
        )
        {
            _logger.LogWarning(
                "Picking failed: unable to retrieve pick position for entity ID {EntityId} at primitive ID {PrimitiveId} and instance ID {InstanceId}",
                entityId,
                primitiveId,
                instanceId
            );
            return false;
        }
        result = new()
        {
            Entity = entity,
            PrimitiveId = primitiveId,
            InstanceId = instanceId,
            WorldPosition = worldPosition,
            PickGeometryType = pickedType,
            Ray = ray,
        };
        return true;
    }

    private static bool TryGetCapPosition(
        RenderContext context,
        uint primitiveId,
        Ray ray,
        out Vector3 position,
        out PickedGeometryType geometryType
    )
    {
        position = default;
        geometryType = PickedGeometryType.None;
        if (!context.CrossSection.TryGetCapPlane(primitiveId, out var plane))
        {
            return false;
        }
        var distance = -Plane.DotCoordinate(plane, ray.Position) / Vector3.Dot(plane.Normal, ray.Direction);
        if (!float.IsFinite(distance))
        {
            return false;
        }
        position = ray.Position + ray.Direction * distance;
        geometryType = PickedGeometryType.CrossSectionCap;
        return true;
    }

    public static bool TryGetPickPosition(
        this Entity entity,
        uint instanceId,
        uint primitiveId,
        Ray ray,
        out Vector3 position,
        out PickedGeometryType geometryType
    )
    {
        return PickingRegistry.TryGetPickPosition(
            entity,
            instanceId,
            primitiveId,
            ray,
            out position,
            out geometryType
        );
    }

    public static bool TryGetTriangleFromMesh(
        this Entity entity,
        uint primitiveId,
        out Vector3 p0,
        out Vector3 p1,
        out Vector3 p2
    )
    {
        p0 = default;
        p1 = default;
        p2 = default;
        if (!entity.Has<MeshDrawInfo>())
        {
            return false;
        }
        ref var meshInfo = ref entity.Get<MeshDrawInfo>();
        var mesh = meshInfo.Geometry;
        if (mesh is null)
        {
            return false;
        }
        var indices = mesh.Indices;
        var vertices = mesh.Vertices;
        // The geometry may have changed since the frame that was picked
        if (((long)primitiveId + 1) * 3 > indices.Count)
        {
            return false;
        }
        var idx = (int)primitiveId * 3;
        var i0 = (int)indices[idx];
        var i1 = (int)indices[idx + 1];
        var i2 = (int)indices[idx + 2];
        p0 = vertices[i0].ToVector3();
        p1 = vertices[i1].ToVector3();
        p2 = vertices[i2].ToVector3();
        if (meshInfo.Morphing is { } morphing && mesh.HasMorphTargets)
        {
            // Match the GPU-morphed triangle that was rendered (morph targets apply before skinning).
            p0 = morphing.MorphPosition(mesh, i0, p0);
            p1 = morphing.MorphPosition(mesh, i1, p1);
            p2 = morphing.MorphPosition(mesh, i2, p2);
        }
        if (meshInfo.Skinning is { } skinning && mesh.IsSkinned)
        {
            // Match the GPU-skinned triangle that was rendered.
            var influences = mesh.JointInfluences;
            p0 = skinning.SkinPosition(p0, influences[i0]);
            p1 = skinning.SkinPosition(p1, influences[i1]);
            p2 = skinning.SkinPosition(p2, influences[i2]);
        }
        return true;
    }

    /// <summary>
    /// Gets a point of the point cloud of an entity, in the local space of the entity.
    /// </summary>
    /// <param name="entity">The entity with a <see cref="PointDrawInfo"/>.</param>
    /// <param name="pointIndex">
    /// The index of the point. This is the picked instance id, because each point is drawn as an instance.
    /// </param>
    /// <param name="position">The local position of the point.</param>
    /// <returns><c>false</c> if the entity has no such point.</returns>
    public static bool TryGetPointFromPointCloud(
        this Entity entity,
        uint pointIndex,
        out Vector3 position
    )
    {
        position = default;
        if (!entity.Has<PointDrawInfo>())
        {
            return false;
        }
        var pointCloud = entity.Get<PointDrawInfo>().Geometry;
        if (pointCloud is null)
        {
            return false;
        }
        var points = pointCloud.Vertices;
        if (pointIndex >= points.Count)
        {
            return false;
        }
        position = points[(int)pointIndex].ToVector3();
        return true;
    }

    /// <summary>
    /// Gets a segment of the lines of an entity, in the local space of the entity.
    /// </summary>
    /// <param name="entity">The entity with a <see cref="LineDrawInfo"/>.</param>
    /// <param name="instanceId">
    /// The index of the segment. This is the picked instance id, because each segment is drawn as an instance.
    /// </param>
    /// <param name="p0">The local position of the start of the segment.</param>
    /// <param name="p1">The local position of the end of the segment.</param>
    /// <returns><c>false</c> if the entity has no such segment.</returns>
    public static bool TryGetLine(
        this Entity entity,
        uint instanceId,
        out Vector3 p0,
        out Vector3 p1
    )
    {
        p0 = default;
        p1 = default;
        if (!entity.Has<LineDrawInfo>())
        {
            return false;
        }
        var lineGeo = entity.Get<LineDrawInfo>().Geometry;
        if (lineGeo is null)
        {
            return false;
        }
        var vertices = lineGeo.Vertices;
        if (instanceId * 2 >= vertices.Count)
        {
            return false;
        }
        p0 = vertices[(int)instanceId * 2].ToVector3();
        p1 = vertices[(int)instanceId * 2 + 1].ToVector3();
        return true;
    }
}

public static class PickingRegistry
{
    public delegate bool TryGetPickPositionDelegate(
        Entity entity,
        uint instanceId,
        uint primitiveId,
        Ray ray,
        out Vector3 position,
        out PickedGeometryType geometryType
    );

    private static readonly List<TryGetPickPositionDelegate> _pickPositionDelegates = [];

    static PickingRegistry()
    {
        // Register the default TryGetPickPosition implementation
        RegisterPickingHandler(TryGetFromMeshDrawInfo);
        RegisterPickingHandler(TryGetFromPointDrawInfo);
        RegisterPickingHandler(TryGetFromLineDrawInfo);
        RegisterPickingHandler(TryGetFromBillboardDrawInfo);
    }

    public static void RegisterPickingHandler(TryGetPickPositionDelegate del)
    {
        if (!_pickPositionDelegates.Contains(del))
        {
            _pickPositionDelegates.Add(del);
        }
    }

    public static void UnregisterPickingHandler(TryGetPickPositionDelegate del)
    {
        _pickPositionDelegates.Remove(del);
    }

    internal static bool TryGetPickPosition(
        Entity entity,
        uint instanceId,
        uint primitiveId,
        Ray ray,
        out Vector3 position,
        out PickedGeometryType geometryType
    )
    {
        foreach (var del in _pickPositionDelegates.AsValueEnumerable())
        {
            if (del(entity, instanceId, primitiveId, ray, out position, out geometryType))
            {
                return true;
            }
        }
        position = default;
        geometryType = PickedGeometryType.None;
        return false;
    }

    public static void ClearPickingHandlers()
    {
        _pickPositionDelegates.Clear();
    }

    private static bool TryGetFromMeshDrawInfo(
        this Entity entity,
        uint instanceId,
        uint primitiveId,
        Ray ray,
        out Vector3 position,
        out PickedGeometryType geometryType
    )
    {
        position = default;
        geometryType = PickedGeometryType.None;
        if (entity.Has<MeshDrawInfo>() && entity.TryGetTriangleFromMesh(primitiveId, out var p0, out var p1, out var p2))
        {
            if (entity.Has<WorldTransform>())
            {
                ref var transform = ref entity.Get<WorldTransform>();
                p0 = Vector3.Transform(p0, transform.Value);
                p1 = Vector3.Transform(p1, transform.Value);
                p2 = Vector3.Transform(p2, transform.Value);
            }
            ref var meshComponent = ref entity.Get<MeshDrawInfo>();
            if (meshComponent.Instancing is not null)
            {
                if (instanceId >= meshComponent.Instancing.Transforms.Count)
                {
                    return false;
                }
                var instanceTransform = meshComponent
                    .Instancing!.Transforms[(int)instanceId]
                    .ToMatrix();
                p0 = Vector3.Transform(p0, instanceTransform);
                p1 = Vector3.Transform(p1, instanceTransform);
                p2 = Vector3.Transform(p2, instanceTransform);
            }
            if (!ray.Intersects(ref p0, ref p1, ref p2, out position))
            {
                position = GetNearestHit(ray, p0, p1, p2);
            }
            geometryType = PickedGeometryType.Mesh;
            return true;
        }
        return false;
    }

    /// <summary>
    /// Gets the hit on a triangle which the GPU rendered at the picked pixel, but which the ray misses. This
    /// happens at its edges, because the ray does not go through the exact sample position, and for triangles
    /// that are too small or too edge-on for the ray test.
    /// </summary>
    private static Vector3 GetNearestHit(Ray ray, Vector3 p0, Vector3 p1, Vector3 p2)
    {
        var center = (p0 + p1 + p2) / 3;
        var normal = Vector3.Cross(p1 - p0, p2 - p0);
        var distance = Vector3.Dot(normal, p0 - ray.Position) / Vector3.Dot(normal, ray.Direction);
        if (!float.IsFinite(distance) || distance < 0)
        {
            // Parallel to the triangle: use the point of the ray that is nearest to it
            distance = Vector3.Dot(center - ray.Position, ray.Direction) / ray.Direction.LengthSquared();
        }
        var point = ray.Position + ray.Direction * distance;
        Collision.ClosestPointPointTriangle(ref point, ref p0, ref p1, ref p2, out var nearest);
        return nearest;
    }

    private static bool TryGetFromPointDrawInfo(
        this Entity entity,
        uint instanceId,
        uint primitiveId,
        Ray ray,
        out Vector3 position,
        out PickedGeometryType geometryType
    )
    {
        position = default;
        geometryType = PickedGeometryType.None;
        if (entity.Has<PointDrawInfo>() && entity.TryGetPointFromPointCloud(instanceId, out position))
        {
            if (entity.Has<WorldTransform>())
            {
                ref var transform = ref entity.Get<WorldTransform>();
                position = Vector3.Transform(position, transform.Value);
            }
            geometryType = PickedGeometryType.Point;
            return true;
        }
        return false;
    }

    private static bool TryGetFromLineDrawInfo(
        this Entity entity,
        uint instanceId,
        uint primitiveId,
        Ray ray,
        out Vector3 position,
        out PickedGeometryType geometryType
    )
    {
        position = default;
        geometryType = PickedGeometryType.None;
        if (entity.Has<LineDrawInfo>() && entity.TryGetLine(instanceId, out var p0, out var p1))
        {
            if (entity.Has<WorldTransform>())
            {
                ref var transform = ref entity.Get<WorldTransform>();
                p0 = Vector3.Transform(p0, transform.Value);
                p1 = Vector3.Transform(p1, transform.Value);
            }
            // The ray misses the segment, because the line is drawn with a width
            ray.GetRayToLineDistance(p0, p1, out _, out position, out _, out _);
            geometryType = PickedGeometryType.Line;
            return true;
        }
        return false;
    }

    private static bool TryGetFromBillboardDrawInfo(
        this Entity entity,
        uint instanceId,
        uint primitiveId,
        Ray ray,
        out Vector3 position,
        out PickedGeometryType geometryType
    )
    {
        position = default;
        geometryType = PickedGeometryType.None;
        if (entity.Has<BillboardDrawInfo>())
        {
            position = entity.Get<WorldTransform>().Value.Translation;
            geometryType = PickedGeometryType.Billboard;
            return true;
        }
        return false;
    }
}
