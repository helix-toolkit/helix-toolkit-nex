namespace HelixToolkit.Nex.Interop.DirectX;

/// <summary>
/// Converts DXGI/D3D9 LUID values to the 8-byte little-endian representation used by
/// <c>VulkanContextConfig.RequiredDeviceLuid</c>.
/// </summary>
public static class LuidUtils
{
    /// <summary>
    /// The number of bytes in the LUID representation used by Vulkan and DXGI.
    /// </summary>
    public const int LuidSize = 8;

    /// <summary>
    /// Returns <c>true</c> when the value is an 8-byte LUID.
    /// </summary>
    public static bool IsValid(ReadOnlySpan<byte> luid) => luid.Length == LuidSize;

    /// <summary>
    /// Converts a DXGI LUID to its 8-byte little-endian representation.
    /// </summary>
    public static byte[] ToBytes(in Vortice.Luid luid) => ToBytes(luid.LowPart, luid.HighPart);

    /// <summary>
    /// Converts a D3D9 LUID to its 8-byte little-endian representation.
    /// </summary>
    public static byte[] ToBytes(in Vortice.Direct3D9.Luid luid) =>
        ToBytes(luid.LowPart, luid.HighPart);

    /// <summary>
    /// Returns <c>true</c> when the 8-byte LUID matches the supplied DXGI LUID.
    /// </summary>
    public static bool Matches(ReadOnlySpan<byte> luid, in Vortice.Luid candidate)
    {
        if (!IsValid(luid))
        {
            return false;
        }

        return BitConverter.ToUInt32(luid[..4]) == candidate.LowPart
            && BitConverter.ToInt32(luid[4..]) == candidate.HighPart;
    }

    /// <summary>
    /// Returns <c>true</c> when both 8-byte LUID values are equal.
    /// </summary>
    public static bool Matches(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right) =>
        IsValid(left) && IsValid(right) && left.SequenceEqual(right);

    private static byte[] ToBytes(uint lowPart, int highPart)
    {
        var result = new byte[8];
        BitConverter.GetBytes(lowPart).CopyTo(result, 0);
        BitConverter.GetBytes(highPart).CopyTo(result, 4);
        return result;
    }
}
