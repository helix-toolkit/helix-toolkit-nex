using System.Diagnostics;

namespace HelixToolkit.Nex.Tests;

/// <summary>Changes process-wide settings, so it cannot run next to other tests.</summary>
[TestClass]
[DoNotParallelize]
public sealed class HxDebugTests
{
    private sealed class CountingListener : TraceListener
    {
        public int Failures { get; private set; }

        public override void Fail(string? message, string? detailMessage) => ++Failures;

        public override void Write(string? message) { }

        public override void WriteLine(string? message) { }
    }

    [TestMethod]
    public void OverlappingScopes_RestoreTheAssertions()
    {
        var listeners = System.Diagnostics.Trace.Listeners.Cast<TraceListener>().ToArray();
        var previous = HxDebug.EnableDebugAssertions;
        var listener = new CountingListener();
        System.Diagnostics.Trace.Listeners.Clear();
        System.Diagnostics.Trace.Listeners.Add(listener);
        try
        {
            HxDebug.EnableDebugAssertions = true;
            var first = HxDebug.TemporarilyDisableAsserts();
            var second = HxDebug.TemporarilyDisableAsserts();

            // As if two threads leave their scopes in the order they entered them
            first.Dispose();
            first.Dispose();
            HxDebug.Assert(false, "Expected by the test.");
            Assert.AreEqual(0, listener.Failures);

            second.Dispose();
            HxDebug.Assert(false, "Expected by the test.");
            Assert.IsTrue(HxDebug.EnableDebugAssertions);
#if DEBUG
            Assert.AreEqual(1, listener.Failures);
#endif
        }
        finally
        {
            HxDebug.EnableDebugAssertions = previous;
            System.Diagnostics.Trace.Listeners.Clear();
            System.Diagnostics.Trace.Listeners.AddRange(listeners);
        }
    }
}
