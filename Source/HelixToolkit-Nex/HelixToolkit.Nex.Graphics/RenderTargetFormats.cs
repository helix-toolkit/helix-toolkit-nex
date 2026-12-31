namespace HelixToolkit.Nex.Graphics;

/// <summary>
/// The formats of the targets shared by all render nodes and materials of one engine. Pipelines bake
/// the formats in, so they are fixed before the first pipeline is created and never change afterwards.
/// </summary>
/// <param name="depthFormat">The format of the scene depth buffer, with or without stencil.</param>
public sealed class RenderTargetFormats(Format depthFormat)
{
    /// <summary>
    /// Uses <see cref="GraphicsSettings.DepthBufferFormat"/> for the scene depth buffer.
    /// </summary>
    public RenderTargetFormats()
        : this(GraphicsSettings.DepthBufferFormat) { }

    /// <summary>
    /// Gets the format of the scene depth buffer. Every pipeline drawing with it must use it as
    /// <see cref="RenderPipelineDesc.DepthFormat"/>.
    /// </summary>
    public Format DepthFormat { get; } =
        depthFormat.IsDepthFormat()
            ? depthFormat
            : throw new ArgumentException($"{depthFormat} is not a depth format.", nameof(depthFormat));

    /// <summary>
    /// Gets a value indicating whether the scene depth buffer has a stencil aspect.
    /// </summary>
    public bool HasStencil => DepthFormat.IsStencilFormat();

    /// <summary>
    /// Gets the <see cref="RenderPipelineDesc.StencilFormat"/> of pipelines drawn in a pass that uses the
    /// stencil aspect, or <see cref="Format.Invalid"/> if there is none. Pipelines of all other passes
    /// leave it unset.
    /// </summary>
    public Format StencilFormat => HasStencil ? DepthFormat : Format.Invalid;
}
