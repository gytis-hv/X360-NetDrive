using System.Collections.Concurrent;

namespace X360NetDrive.Server.Cli;

/// <summary>One log message kept for the scan display.</summary>
internal sealed record LogLine(LogLevel Level, string Text);

/// <summary>
/// Keeps the latest log messages instead of printing them, so a live display is not torn by lines written
/// into it. The display shows the most recent ones; nothing is lost that a plain console would have shown
/// only as it scrolled past.
/// </summary>
internal sealed class MessageLog : ILoggerProvider
{
    private const int Capacity = 200;
    private readonly ConcurrentQueue<LogLine> lines = new();

    public IReadOnlyList<LogLine> Recent(int count) => [.. lines.TakeLast(count)];

    public ILogger CreateLogger(string categoryName) => new Sink(this);

    public void Dispose()
    {
    }

    private void Add(LogLevel level, string text)
    {
        lines.Enqueue(new LogLine(level, text));
        while (lines.Count > Capacity)
            lines.TryDequeue(out _);
    }

    private sealed class Sink(MessageLog owner) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel is >= LogLevel.Information and < LogLevel.None;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
                return;
            string text = formatter(state, exception);
            owner.Add(logLevel, exception is null ? text : $"{text}: {exception.Message}");
        }
    }
}
