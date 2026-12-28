# Shader Editor

Edits the GLSL files of the engine next to a scene that is rendered with them. It demonstrates
[shader hot reload](../../../HelixToolkit.Nex.Engine/README.md): the editor only saves the files, and the
engine rebuilds the affected pipelines at the start of the next frame.

```
dotnet run --project Source/HelixToolkit-Nex/Samples/Integration/ShaderEditor
```

![Image](Screenshots/Sample.jpg)

- Save with `Ctrl+S`, or enable **Auto** to save while typing. Files changed by another editor are reloaded too.
  If such a file has unsaved edits here, choose between **Overwrite** and **Load file**.
- If a shader does not compile, the scene keeps the previous version. Click an error to scroll to its line.
- **Revert** restores the file as it was when it was opened or last changed by another editor, and saves it.
- Closing the window asks about unsaved edits. With **Auto**, they are saved.
- Rotate the camera with the right mouse button, pan with the middle one and zoom with the wheel.

> The sample edits the files in `HelixToolkit.Nex.Shaders` of this repository. To leave them alone, copy the
> folder and pass the path of the copy as argument.
