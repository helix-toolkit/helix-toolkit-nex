using System.Runtime.CompilerServices;

namespace HelixToolkit.Nex;

/// <summary>
/// Provides debugging and assertion utilities for the Helix Toolkit.
/// </summary>
public sealed class HxDebug
{
    private static readonly ILogger logger = LogManager.Create<HxDebug>();
    private static int _disabledScopes;

    /// <summary>
    /// Gets or sets a value indicating whether debug assertions are enabled for the application.
    /// </summary>
    /// <remarks>When enabled, additional runtime checks may be performed to help identify programming errors
    /// during development. This setting is typically used in debug builds and may impact performance if enabled in
    /// production.</remarks>
    public static bool EnableDebugAssertions { get; set; } = false;

    /// <summary>
    /// Asserts that a condition is true. If the condition is false, an error message is logged and,
    /// if debug assertions are enabled, a debug assertion failure is triggered.
    /// </summary>
    /// <param name="cond">The condition to check.</param>
    /// <param name="message">Optional message to log if the assertion fails. Defaults to empty string.</param>
    /// <param name="function">The name of the calling function (automatically populated by the compiler).</param>
    public static void Assert(
        bool cond,
        string message = "",
        [CallerMemberName] string function = ""
    )
    {
        if (!cond)
        {
            logger.LogError($"Assertion failed in {function}: {message}");
            if (EnableDebugAssertions && Volatile.Read(ref _disabledScopes) == 0)
            {
                Debug.Assert(false, message);
            }
        }
    }

    /// <summary>
    /// Only logs failed assertions, in the whole process, until the returned scope is disposed. Scopes may
    /// overlap, also on different threads.
    /// </summary>
    public static DisableAssertScope TemporarilyDisableAsserts() => new DisableAssertScope();

    static HxDebug()
    {
#if DEBUG
        EnableDebugAssertions = true;
#endif
        logger.LogInformation("HxDebug initialized. EnableDebugAssertions = {EnableDebugAssertions}", EnableDebugAssertions);
    }


    public struct DisableAssertScope : IDisposable
    {
        private bool _active;

        public DisableAssertScope()
        {
            _active = true;
            Interlocked.Increment(ref _disabledScopes);
        }

        public void Dispose()
        {
            if (_active)
            {
                _active = false;
                Interlocked.Decrement(ref _disabledScopes);
            }
        }
    }
}
