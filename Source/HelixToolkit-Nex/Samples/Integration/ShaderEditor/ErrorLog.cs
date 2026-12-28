using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace ShaderEditor;

/// <summary>
/// Collects the error messages of the engine, so that the editor can show the output of the shader compiler.
/// </summary>
internal sealed class ErrorLog : ILoggerFactory
{
    private readonly ConcurrentQueue<string> _errors = new();

    public void Clear() => _errors.Clear();

    /// <summary>
    /// Removes and returns the collected messages.
    /// </summary>
    public List<string> Take()
    {
        var errors = new List<string>();
        while (_errors.TryDequeue(out var error))
        {
            errors.Add(error);
        }
        return errors;
    }

    public ILogger CreateLogger(string categoryName) => new Logger(categoryName, _errors);

    public void AddProvider(ILoggerProvider provider) { }

    public void Dispose() { }

    private sealed class Logger(string name, ConcurrentQueue<string> errors) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) =>
            logLevel >= LogLevel.Warning && logLevel != LogLevel.None;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        )
        {
            if (!IsEnabled(logLevel))
            {
                return;
            }
            var message = formatter(state, exception);
            if (exception is not null)
            {
                message += Environment.NewLine + exception.Message;
            }
            Console.WriteLine($"{logLevel}: [{name}] {message}");
            if (logLevel >= LogLevel.Error)
            {
                errors.Enqueue(message);
            }
        }
    }
}
