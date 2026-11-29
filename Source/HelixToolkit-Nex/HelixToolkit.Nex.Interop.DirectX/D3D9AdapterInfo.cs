using Vortice.Direct3D9;

namespace HelixToolkit.Nex.Interop.DirectX;

/// <summary>
/// Queries the adapter LUID used by the WPF D3D9Ex path.
/// </summary>
public static class D3D9AdapterInfo
{
    /// <summary>
    /// Gets the 8-byte LUID of the given D3D9 adapter. D3D9Ex selects the adapter that drives the
    /// primary display, which is also the adapter WPF's <c>D3DImage</c> back buffer must live on.
    /// </summary>
    /// <param name="adapterIndex">The D3D9 adapter index. The WPF path currently uses adapter 0.</param>
    public static byte[] GetAdapterLuid(uint adapterIndex = 0)
    {
        D3D9.Direct3DCreate9Ex(out IDirect3D9Ex context).CheckError();
        try
        {
            return LuidUtils.ToBytes(context.GetAdapterLuid(adapterIndex));
        }
        finally
        {
            context.Dispose();
        }
    }
}
