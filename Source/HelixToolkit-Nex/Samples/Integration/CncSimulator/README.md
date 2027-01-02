# CNC Simulator

Runs G-code on a 3-axis mill and cuts the stock live, using
[HelixToolkit.Nex.Geometries.Crater](../../../HelixToolkit.Nex.Geometries.Crater/README.md).

![Bracket](Screenshots/Bracket.png)

A rapid move that goes through the stock is reported as a crash:

![Crash](Screenshots/Crash.png)

It shows how to:

- cut a whole move at once, with the convex hull of the tool at its start and end (`SweptVolume.cs`);
- cut the same mesh many hundred times without breaking it (`SolidCutter.cs`);
- cut in the background ahead of the tool, so that a slow cut does not stop it, and slow the machine down smoothly if the
  cutter cannot keep up (`StockCutter.cs`, `Machine.cs`);
- leave cores free for the renderer while Crater is busy (`Program.cs`);
- keep the mesh to cut free of normals and colors, and add them in the background only to draw it (`PaintedMesh.cs`,
  `StockPreview.cs`);
- build a machine from nodes that move each other (`CncSimulatorScene.cs`).

## Run

```sh
dotnet run --project Source/HelixToolkit-Nex/Samples/Integration/CncSimulator/CncSimulator.csproj
```

Add the path of a G-code file to open your own program:

```sh
dotnet run --project Source/HelixToolkit-Nex/Samples/Integration/CncSimulator/CncSimulator.csproj -- part.nc
```

- **Right drag** / **middle drag** / **wheel**: orbit, pan, zoom

## Programs

| Program   | Purpose |
| --------- | ------- |
| `Bracket` | Facing, a step, pockets, slots, holes and a chamfer with four tools. |
| `Crash`   | A rapid move at the wrong height. |
| `Relief`  | A curved surface with a ball end mill. |

The origin is the center of the top face of the stock. Two comments describe what the G-code itself does not:

```
(STOCK X100 Y70 Z20)
(TOOL T1 FLAT D10)
(TOOL T2 VBIT D10 A90)
```

The shape of a tool is `FLAT`, `BALL`, `VBIT` or `DRILL`. `A` is the angle of a pointed tip.

Supported are G0 to G3 (arcs in the XY plane with I and J or R, also as a helix), G20, G21, G28, G90, G91, T with M6, F, M2
and M30. Codes that make no difference here, such as G4, G43, G54, spindle and coolant, are ignored. Other codes and axes,
such as drilling cycles, cutter compensation, subprograms and rotary axes, are an error.

## Limits

- Only crashes of rapid moves are found. The holder and the machine are not checked.
- Curves are made of straight pieces. An arc is at most 0.02 mm away from its pieces, and a tool has 32 sides.
- To repair a cut that has failed, the tool can become up to 0.03 mm larger.
- Each cut takes longer when the stock has more triangles. Long programs for curved surfaces are slower than the machine.
- On Windows the sample limits Crater to half of the cores. On Linux, set `RAYON_NUM_THREADS` before the start to do the
  same.
