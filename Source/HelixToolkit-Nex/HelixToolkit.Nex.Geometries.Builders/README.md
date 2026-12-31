```markdown
# HelixToolkit.Nex.Geometries.Builders

The `HelixToolkit.Nex.Geometries.Builders` package provides a set of utilities for constructing and manipulating 3D geometrical shapes and meshes. It is a part of the HelixToolkit-Nex engine, which is designed for high-performance 3D graphics rendering using the Vulkan API. This package specifically focuses on building complex geometries such as meshes, polygons, and other 3D shapes, facilitating operations like triangulation, contour slicing, and mesh simplification.

## Overview

The `HelixToolkit.Nex.Geometries.Builders` package is responsible for:
- Constructing 3D mesh geometries from basic shapes.
- Performing operations like triangulation and contour slicing.
- Simplifying meshes using advanced algorithms.
- Supporting various geometric transformations and operations.

This package fits into the HelixToolkit-Nex engine by providing the foundational tools necessary for creating and manipulating 3D objects, which are then rendered using the Vulkan API.

## Key Types

| Type Name               | Description                                                                 |
|-------------------------|-----------------------------------------------------------------------------|
| `BoxFaces`              | Enum representing the faces of a box.                                       |
| `ContourHelper`         | Class for calculating contour slices through 3D meshes.                     |
| `CuttingEarsTriangulator` | Static class implementing the cutting ears triangulation algorithm.        |
| `LineGeometryBuilder`   | Static class for constructing line-list geometries for visual indicators.   |
| `MeshBuilder`           | Class for constructing `Geometry` objects with various shapes.              |
| `MeshFaces`             | Enum representing different mesh face configurations.                       |
| `MeshGeometryHelper`    | Extension methods for triangle `Geometry` objects, e.g. cutting and finding edges. |
| `MeshSimplification`    | Class implementing mesh simplification using the Fast-Quadric-Mesh-Simplification algorithm. |
| `Polygon`               | Class representing a 2D polygon.                                            |
| `Polygon3D`             | Class representing a 3D polygon.                                            |
| `SweepLinePolygonTriangulator` | Static class for triangulating polygons using the sweep line algorithm. |

## Usage Examples

### Creating a Box Mesh

```csharp
var meshBuilder = new MeshBuilder();
meshBuilder.AddBox(new Vector3(0, 0, 0), 1, 1, 1);
Geometry box = meshBuilder.ToGeometry();
```

### Triangulating a Polygon

```csharp
var polygonPoints = new List<Vector2>
{
    new Vector2(0, 0),
    new Vector2(1, 0),
    new Vector2(1, 1),
    new Vector2(0, 1)
};
var indices = SweepLinePolygonTriangulator.Triangulate(polygonPoints);
```

### Simplifying a Mesh

```csharp
var meshSimplification = new MeshSimplification(originalMesh);
Geometry simplifiedMesh = meshSimplification.Simplify(targetCount: 100);
```

### Building a Direction Arrow

```csharp
var geometry = LineGeometryBuilder.BuildDirectionArrow(
    new Color4(1, 0, 0, 1), // Red color
    new Vector3(0, 1, 0),   // Direction
    length: 10f
);
```

### Building a Spot Cone

```csharp
var spotCone = LineGeometryBuilder.BuildSpotCone(
    range: 15f,
    spotAngles: new Vector2(0.9f, 0.8f),
    color: new Color4(0, 1, 0, 1) // Green color
);
```

## Architecture Notes

- **Design Patterns**: The package employs several design patterns, including the Builder pattern for constructing complex mesh geometries and the Strategy pattern for different triangulation algorithms.
- **Dependencies**: This package depends on other HelixToolkit-Nex packages, such as `HelixToolkit.Nex.Maths` for mathematical operations and vector manipulations.
- **Performance**: The package is optimized for performance with features like caching and SIMD optimizations for vector operations.
- **Integration**: It integrates seamlessly with the HelixToolkit-Nex engine's ECS and Render Graph systems, allowing for efficient rendering and manipulation of 3D objects.

This package is crucial for developers working with the HelixToolkit-Nex engine, providing the tools necessary to create and manipulate 3D geometries efficiently.

## Recent Changes

### New Features

- **LineGeometryBuilder**: Added a new static class `LineGeometryBuilder` for creating line-list geometries used for visual indicators such as direction arrows and spot cones. This class provides methods like `BuildDirectionArrow` and `BuildSpotCone` to facilitate the creation of these geometries.

### `MeshGeometry3D` removed

`MeshBuilder` and the mesh helpers now work directly with `Geometry`:

- `meshBuilder.ToMesh().ToGeometry()` is now `meshBuilder.ToGeometry()`.
- `MeshGeometryHelper`, `MeshSimplification`, `ContourHelper` and `MeshBuilder.Append` take and return `Geometry`.
- `MeshBuilder.ComputeTangents(MeshGeometry3D)` is replaced by `TangentGenerator.ComputeTangents(Geometry)`.

The geometry has its own copy of the data, so later changes to the builder do not affect it. Call `Reset()` to start a new mesh with the same builder.

### Bug fixes

- Missing normals and texture coordinates are now created by `AddSubdivisionSphere`, `AddRegularIcosahedron` with shared vertices, `AddPolygon` and `Append`, which made the export fail before.
- `AddSurfaceOfRevolution` and `AddTorus` with a tube wider than the torus no longer throw.
- `AddDodecahedron`, `AddExtrudedGeometry` and the front cap of `AddTube` are correct when the builder already contains other shapes.
- `AddOctahedron` creates an octahedron with the given half height instead of a pyramid.
- `AddTorus` with a torus diameter of 0 creates a sphere with the tube *diameter*, not twice its size.
- Exported tangents contain the handedness in `W`. It was always `1`, which inverted normal maps where the texture is mirrored.
- `Scale` keeps normals perpendicular to the surface and the front faces outside when mirroring.
- `Cut` and `GetContourSegments` support planes with a non-unit normal and planes through vertices.
- Degenerate triangles no longer create `NaN` normals or tangents.

### Target Framework Update

- The target framework for the `HelixToolkit.Nex.Geometries.Builders` package has been updated from `net9.0` to `net10.0`. This change may require updates to your development environment to ensure compatibility with the latest .NET features and improvements.
```
