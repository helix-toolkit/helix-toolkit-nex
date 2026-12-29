# Cross Section

Cuts a bearing assembly with up to three planes and fills the cuts.

![One plane](Screenshots/Sample.jpg)

![Two planes](Screenshots/TwoPlanes.jpg)

It shows how to:

- add the feature with `EngineBuilder.WithCrossSection()`;
- pass planes to a viewport with `RenderContext.CrossSection.SetPlanes(...)`. The side the normal points
  to is kept;
- drag a plane with a gizmo, using an own `IGizmoManipulator` (`SectionPlane.cs`);
- set the fill color, hatching and shadow options of `CrossSectionConfig`;
- leave parts whole with `MeshNode.Clippable`, and open meshes unfilled with
  `MeshNode.HasCrossSectionCap`;
- detect a click on a cut surface with `PickedGeometryType.CrossSectionCap`.

## Run

```sh
dotnet run --project Source/HelixToolkit-Nex/Samples/Integration/CrossSection/CrossSection.csproj
```

- **Left drag a gizmo handle**: move or rotate the selected plane
- **Left click**: show the part under the pointer
- **Right drag** / **middle drag** / **wheel**: orbit, pan, zoom
