using System.Runtime.InteropServices;
using Vortice.DXGI;

namespace HelixToolkit.Nex.Interop.DirectX;

/// <summary>
/// Provides raw <see cref="IDXGIKeyedMutex"/> acquire/release calls that preserve the HRESULT.
/// Vortice's managed wrappers call <c>CheckError</c> and discard the result, which makes
/// <c>WAIT_TIMEOUT</c> and <c>WAIT_ABANDONED</c> indistinguishable from success even though both
/// are non-negative HRESULTs.
/// </summary>
public static unsafe class KeyedMutexInterop
{
    /// <summary>HRESULT returned when the keyed mutex was not released before the timeout.</summary>
    public const int WaitTimeoutHResult = 0x00000102;

    /// <summary>HRESULT returned when the previous owner abandoned the keyed mutex.</summary>
    public const int WaitAbandonedHResult = 0x00000080;

    /// <summary>Acquires the keyed mutex and returns the raw HRESULT.</summary>
    public static int AcquireSync(IDXGIKeyedMutex mutex, ulong key, int milliseconds)
    {
        ArgumentNullException.ThrowIfNull(mutex);
        nint* vtable = *(nint**)mutex.NativePointer;
        var acquire = (delegate* unmanaged[Stdcall]<nint, ulong, int, int>)vtable[8];
        return acquire(mutex.NativePointer, key, milliseconds);
    }

    /// <summary>Releases the keyed mutex and returns the raw HRESULT.</summary>
    public static int ReleaseSync(IDXGIKeyedMutex mutex, ulong key)
    {
        ArgumentNullException.ThrowIfNull(mutex);
        nint* vtable = *(nint**)mutex.NativePointer;
        var release = (delegate* unmanaged[Stdcall]<nint, ulong, int>)vtable[9];
        return release(mutex.NativePointer, key);
    }

    /// <summary>Throws unless the HRESULT is exactly <c>S_OK</c>.</summary>
    public static void ThrowIfNotOk(int hresult)
    {
        if (hresult == 0)
        {
            return;
        }

        if (hresult < 0)
        {
            Marshal.ThrowExceptionForHR(hresult);
        }

        throw new InvalidOperationException($"Unexpected keyed-mutex HRESULT 0x{hresult:X8}.");
    }
}
