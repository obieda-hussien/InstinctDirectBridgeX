using Microsoft.Extensions.Logging;

namespace Bridge.Core.Logging;

/// <summary>Minimal daily-rolling file logger. No external dependency, no log shipping.</summary>
public sealed class RollingFileLoggerProvider : ILoggerProvider
{
    private readonly string _directory;
    private readonly int _retentionDays;
    private readonly object _gate = new();

    public RollingFileLoggerProvider(string directory, int retentionDays = 14)
    {
        _directory = directory;
        _retentionDays = retentionDays;
        Directory.CreateDirectory(_directory);
        Prune();
    }

    public ILogger CreateLogger(string categoryName) => new FileLogger(this, categoryName);

    private void Prune()
    {
        try
        {
            var cutoff = DateTime.UtcNow.AddDays(-Math.Max(1, _retentionDays));
            foreach (var file in Directory.EnumerateFiles(_directory, "bridge-*.log"))
            {
                if (File.GetLastWriteTimeUtc(file) < cutoff) File.Delete(file);
            }
        }
        catch { /* pruning is best effort */ }
    }

    private void Write(string category, LogLevel level, string message, Exception? ex)
    {
        var line = DateTimeOffset.UtcNow.ToString("O") + " [" + level + "] " + category + ": " + message
                   + (ex is null ? "" : " :: " + ex.GetType().Name + ": " + ex.Message) + Environment.NewLine;
        lock (_gate)
        {
            try
            {
                var path = Path.Combine(_directory, "bridge-" + DateTime.UtcNow.ToString("yyyyMMdd") + ".log");
                File.AppendAllText(path, line);
            }
            catch { /* never throw from a logger */ }
        }
    }

    public void Dispose() { }

    private sealed class FileLogger : ILogger
    {
        private readonly RollingFileLoggerProvider _provider;
        private readonly string _category;
        public FileLogger(RollingFileLoggerProvider provider, string category)
        {
            _provider = provider;
            _category = category;
        }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;
            _provider.Write(_category, logLevel, formatter(state, exception), exception);
        }
    }
}
