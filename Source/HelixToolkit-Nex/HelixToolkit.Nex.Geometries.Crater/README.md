# HelixToolkit.Nex.Geometries.Crater

Cuts, joins, repairs and simplifies `Geometry` objects with [Crater](https://github.com/UverseLabs/crater) (NuGet package `Crater.Mesh`).

## Key types

| Type                       | Purpose |
| -------------------------- | ------- |
| `CraterGeometryExtensions` | `Subtract`, `Union`, `Intersect`, `Split`, `Repair` and `Simplify` for `Geometry`. |
| `CraterMeshConverter`      | `ToCraterMesh`, `ToGeometry` and `CopyTo` convert in both directions. They open up everything else in Crater. |
| `MissingNormals`           | How normals are generated when Crater returns a mesh without any: `Flat` or `Smooth`. |

All types are in the namespace `HelixToolkit.Nex.Geometries`.

## Usage

```csharp
using System.Numerics;
using HelixToolkit.Nex.Geometries;

// The tool is placed in the local space of the body
using var drilled = body.Subtract(drill, Matrix4x4.CreateTranslation(1, 0, 0));

// Both halves are closed. A side without triangles is null.
var (front, back) = body.Split(new Plane(Vector3.UnitX, 0));

// Booleans need closed meshes
using var closed = scan.Repair();
using var coarse = scan.Simplify(0.25);
```

For two objects in a scene, the transform of the tool is `toolWorld * inverse(bodyWorld)`.

### Other operations, and several in a row

Each call above converts to a Crater mesh and back. Convert once to chain operations, or to use one of the others, such as `Remesh`, `Smooth`, `Offset` or `Slice`:

```csharp
using Crater;
using HelixToolkit.Nex.Geometries;

using var mesh = body.ToCraterMesh();
using var tool = drill.ToCraterMesh();
using var cut = Cpu.Subtract(mesh, tool);
using var even = Cpu.Remesh(cut, 0.1);
var result = even.ToGeometry(MissingNormals.Smooth);
```

`Gpu` works in the same way on its own graphics device. It does not share buffers with the HelixToolkit Nex Vulkan context, so results pass through the CPU.

### Interactive cutting

Keep the Crater meshes, and write each result into one dynamic geometry:

```csharp
var shown = mesh.ToGeometry(isDynamic: true);
engine.Add(shown);
meshNode.Geometry = shown;

// Whenever the tool has moved, on the render thread
using var cut = Cpu.Subtract(mesh, (tool, toolTransform));
cut.CopyTo(shown);
```

The [CraterCutting sample](https://github.com/helix-toolkit/helix-toolkit-nex/tree/develop/Source/HelixToolkit-Nex/Samples/Integration/CraterCutting) does this, with the cut running in the background.

## Notes

- Only triangle lists are supported, with or without indices.
- Positions, normals, `TexCoord`, tangents and vertex colors are converted. `TexCoord1`, joint influences and morph targets are lost.
- If only one input of a cut has vertex colors, the result has them, too. The surfaces of the other input are white.
- `Repair` drops texture coordinates, tangents and colors.
- If an input has tangents, the results of the other operations have them, too. Where Crater has none, for example on cut surfaces or after `Simplify`, they are generated. Results that you convert yourself with `ToGeometry` only get them on cut surfaces; call `TangentGenerator.ComputeTangents` if Crater dropped them all.
- A cut that removes everything returns a geometry without vertices. You can pass it to the operations above, where it has no volume. `ToCraterMesh` throws an `InvalidInputException` for it.
- `Subtract`, `Union` and `Intersect` throw an `OpenMeshException` for meshes with holes. Call `Repair` first, or set `AllowOpen`. Other errors are a `CraterException`, too.
- `CopyTo` works with static geometry, too, but each call creates new buffers and packs the indices of all static geometries again. Use dynamic geometry for interactive cuts.
- To only *show* a cut without changing the mesh, the cross sections of `HelixToolkit.Nex.Rendering` are cheaper.

## Platforms

`Crater.Mesh` has native libraries for Windows (x64), Linux (x64 and arm64, glibc) and macOS. It is MIT licensed. Its Windows library comes with `dxcompiler.dll`, which has Microsoft's own license terms.

## Dependencies

- `HelixToolkit.Nex.Geometries`
- `Crater.Mesh`
