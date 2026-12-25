namespace HelixToolkit.Nex.Tests;

[TestClass]
public sealed class NativeHelperPinTests
{
    [TestMethod]
    public unsafe void Pin_KeepsTheArrayInPlaceDuringGarbageCollection()
    {
        // Garbage between the arrays makes a compacting collection move everything that is not pinned.
        var arrays = new int[1000][];
        var handles = new System.Buffers.MemoryHandle[arrays.Length];
        for (var i = 0; i < arrays.Length; ++i)
        {
            _ = new byte[256];
            arrays[i] = [i, i + 1, i + 2, i + 3];
            handles[i] = arrays[i].Pin(1, 2);
        }

        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);

        try
        {
            for (var i = 0; i < arrays.Length; ++i)
            {
                fixed (int* current = &arrays[i][1])
                {
                    Assert.IsTrue(current == handles[i].Pointer, $"Array {i} was moved.");
                }
            }
        }
        finally
        {
            foreach (var handle in handles)
            {
                handle.Dispose();
            }
        }
    }
}
