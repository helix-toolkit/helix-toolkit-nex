namespace HelixToolkit.Nex.Tests;

[TestClass]
public sealed class DisposerTests
{
    private sealed class Resource : IDisposable
    {
        public bool IsDisposed { get; private set; }

        public void Dispose() => IsDisposed = true;
    }

    [TestMethod]
    public void Replace_DisposesOnlyThePreviousObject()
    {
        var first = new Resource();
        var second = new Resource();
        var current = first;

        Disposer.Replace(ref current, second);

        Assert.AreSame(second, current);
        Assert.IsTrue(first.IsDisposed);
        Assert.IsFalse(second.IsDisposed);
    }

    [TestMethod]
    public void Replace_KeepsTheObject_IfItIsTheSame()
    {
        var resource = new Resource();
        var current = resource;

        Disposer.Replace(ref current, resource);

        Assert.IsFalse(resource.IsDisposed);
    }

    [TestMethod]
    public void Replace_KeepsTheObject_IfCreatingTheNewOneThrows()
    {
        var resource = new Resource();
        var current = resource;

        Assert.ThrowsExactly<InvalidOperationException>(() =>
            Disposer.Replace(ref current, Create())
        );

        Assert.AreSame(resource, current);
        Assert.IsFalse(resource.IsDisposed);

        static Resource Create() => throw new InvalidOperationException("Simulated failure.");
    }
}
