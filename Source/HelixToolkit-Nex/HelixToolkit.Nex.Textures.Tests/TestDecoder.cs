namespace HelixToolkit.Nex.Textures.Tests;

/// <summary>A decoder that forwards to a delegate and counts its calls.</summary>
internal sealed class TestDecoder(Func<IntPtr, int, bool, Image?> decode) : IImageDecoder
{
    public int Calls { get; private set; }

    public Image? Decode(IntPtr dataPointer, int dataSize, bool makeACopy)
    {
        Calls++;
        return decode(dataPointer, dataSize, makeACopy);
    }
}
