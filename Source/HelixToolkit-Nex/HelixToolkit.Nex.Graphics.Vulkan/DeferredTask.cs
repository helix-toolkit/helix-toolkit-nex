namespace HelixToolkit.Nex.Graphics.Vulkan;

/// <param name="action">The action to run.</param>
/// <param name="handle">The render submit to wait for.</param>
/// <param name="uploadHandle">The staging upload to wait for, or an empty handle.</param>
internal readonly struct DeferredTask(
    Action action,
    in SubmitHandle handle,
    in SubmitHandle uploadHandle
)
{
    public readonly Action Action = action;
    public readonly SubmitHandle Handle = handle;
    public readonly SubmitHandle UploadHandle = uploadHandle;
};
