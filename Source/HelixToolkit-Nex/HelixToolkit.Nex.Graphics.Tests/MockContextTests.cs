using System.Runtime.InteropServices;
using HelixToolkit.Nex.Graphics.Mock;
using BufferHandle = HelixToolkit.Nex.Handle<HelixToolkit.Nex.Graphics.Buffer>;

namespace HelixToolkit.Nex.Graphics.Tests;

[TestClass]
public sealed class MockContextTests
{
    /// <summary>
    /// A handle that is used twice replaces a live buffer, whose mapped memory is freed then.
    /// </summary>
    [TestMethod]
    public void Handles_StayUnique_AfterMoreThan65536Allocations()
    {
        const int Count = ushort.MaxValue + 10;
        using var context = new MockContext();
        Assert.AreEqual(ResultCode.Ok, context.Initialize());
        var desc = new BufferDesc(BufferUsageBits.Storage, StorageType.HostVisible, 0, sizeof(int));
        var handles = new HashSet<BufferHandle>();
        var buffers = new List<BufferResource>(Count);
        for (var i = 0; i < Count; ++i)
        {
            Assert.AreEqual(ResultCode.Ok, context.CreateBuffer(desc, out var buffer, null));
            buffers.Add(buffer);
            Assert.IsTrue(handles.Add(buffer), $"The handle of buffer {i} is already in use.");
            if (i == 0)
            {
                Marshal.WriteInt32(context.GetMappedPtr(buffer), 42);
            }
        }
        Assert.AreEqual(42, Marshal.ReadInt32(context.GetMappedPtr(buffers[0])));
        buffers.ForEach(buffer => buffer.Dispose());
    }
}
