using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging;
using ZteTrafficMonitor.Core.Logging;

namespace ZteTrafficMonitor.Service;

/// <summary>Daily rolling text log. Every line passes through the secret redactor (passwords never reach the log).</summary>
public sealed class FileLoggerProvider : ILoggerProvider
{
    private readonly string _folder;
    private readonly string _prefix;
    private readonly object _lock = new();
    private readonly ConcurrentDictionary<string, FileLogger> _loggers = new();

    public FileLoggerProvider(string folder, string prefix)
    {
        _folder = folder;
        _prefix = prefix;
        Directory.CreateDirectory(folder);
        Cleanup();
    }

    public ILogger CreateLogger(string categoryName) => _loggers.GetOrAdd(categoryName, c => new FileLogger(this, c));

    internal void Write(string category, LogLevel level, string message, Exception? exception)
    {
        var shortCategory = category.Contains('.') ? category.Substring(category.LastIndexOf('.') + 1) : category;
        var line = new StringBuilder()
            .Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture))
            .Append(" [").Append(level.ToString().ToUpperInvariant()).Append("] ")
            .Append(shortCategory).Append(": ")
            .Append(Redactor.RedactSecrets(message));
        if (exception is not null)
        {
            line.Append(" | ").Append(Redactor.RedactSecrets(exception.GetType().Name + ": " + exception.Message));
        }

        var file = Path.Combine(_folder, $"{_prefix}-{DateTime.Now:yyyyMMdd}.log");
        lock (_lock)
        {
            try
            {
                File.AppendAllText(file, line.AppendLine().ToString(), Encoding.UTF8);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private void Cleanup()
    {
        try
        {
            foreach (var f in new DirectoryInfo(_folder).GetFiles(_prefix + "-*.log"))
            {
                if (f.LastWriteTimeUtc < DateTime.UtcNow.AddDays(-30))
                {
                    f.Delete();
                }
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    public void Dispose()
    {
    }

    private sealed class FileLogger : ILogger
    {
        private readonly FileLoggerProvider _provider;
        private readonly string _category;

        public FileLogger(FileLoggerProvider provider, string category)
        {
            _provider = provider;
            _category = category;
        }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) =>
            logLevel >= LogLevel.Information || (logLevel >= LogLevel.Warning && _category.StartsWith("Microsoft", StringComparison.Ordinal));

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
            {
                return;
            }

            if (_category.StartsWith("Microsoft", StringComparison.Ordinal) && logLevel < LogLevel.Warning)
            {
                return;
            }

            _provider.Write(_category, logLevel, formatter(state, exception), exception);
        }
    }
}
