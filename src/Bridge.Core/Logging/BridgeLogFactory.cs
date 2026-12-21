using Bridge.Core.Configuration;
using Microsoft.Extensions.Logging;

namespace Bridge.Core.Logging;

public static class BridgeLogFactory
{
    public static ILoggerFactory Create(BridgeOptions options, bool includeConsole = true)
    {
        var level = Enum.TryParse<LogLevel>(options.Logging.Level, true, out var parsed) ? parsed : LogLevel.Information;
        return LoggerFactory.Create(builder =>
        {
            builder.SetMinimumLevel(level);
            if (includeConsole) builder.AddSimpleConsole(o => { o.SingleLine = true; o.TimestampFormat = "HH:mm:ss "; });
            if (options.Logging.WriteFiles)
                builder.AddProvider(new RollingFileLoggerProvider(BridgePaths.LogDirectory(options.DataDirectory), options.Logging.RetentionDays));
        });
    }
}
