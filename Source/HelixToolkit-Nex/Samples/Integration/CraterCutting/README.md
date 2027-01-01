# Crater Mesh Cutting

Cuts a body with a tool that you drag, using
[HelixToolkit.Nex.Geometries.Crater](../../../HelixToolkit.Nex.Geometries.Crater/README.md). Unlike the
[CrossSection](../CrossSection/README.md) sample, which only hides a part of the scene, it makes new meshes.

![Subtract](Screenshots/Subtract.png)

![Split](Screenshots/Split.png)

It shows how to:

- subtract, join, intersect and split meshes;
- run the cuts in the background and skip steps when the tool moves faster (`MeshCutter.cs`);
- write every result into one dynamic geometry with `CopyTo` (`CraterCuttingScene.cs`);
- color the cut surfaces with vertex colors, which Crater takes over from the tool;
- continue with a result as the next body.

## Run

```sh
dotnet run --project Source/HelixToolkit-Nex/Samples/Integration/CraterCutting/CraterCutting.csproj
```

- **Left drag a gizmo handle**: move or rotate the tool
- **Right drag** / **middle drag** / **wheel**: orbit, pan, zoom
