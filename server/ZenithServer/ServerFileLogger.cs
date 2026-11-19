namespace ZenithServer;

internal sealed class ServerFileLogger(string directory) : ILoggerProvider
{
    private readonly object _gate = new();
    private StreamWriter? _writer;
    private DateOnly _date;
    private bool _closed;

    public ILogger CreateLogger(string categoryName) => new FileLogger(this, categoryName);

    private void Write(string category, LogLevel level, string message, Exception? exception)
    {
        lock (_gate)
        {
            if (_closed) return;
            var now = DateTime.UtcNow;
            var date = DateOnly.FromDateTime(now);
            try
            {
                if (_writer is null || date != _date)
                {
                    _writer?.Dispose();
                    _writer = null;
                    Directory.CreateDirectory(directory);
                    var options = new FileStreamOptions
                    {
                        Mode = FileMode.Append,
                        Access = FileAccess.Write,
                        Share = FileShare.ReadWrite | FileShare.Delete,
                    };
                    if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                    var path = Path.Combine(directory, FormattableString.Invariant($"server-{date:yyyyMMdd}.log"));
                    _writer = new StreamWriter(new FileStream(path, options)) { AutoFlush = true };
                    _date = date;
                }
                _writer.WriteLine(FormattableString.Invariant($"{now:O} {level} {category}: {message}"));
                if (exception is not null) _writer.WriteLine(exception);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _closed = true;
                Console.Error.WriteLine($"Zenith file logging disabled: {ex.Message}");
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _closed = true;
            try { _writer?.Dispose(); }
            catch (IOException ex) { Console.Error.WriteLine($"Could not close the Zenith log file: {ex.Message}"); }
            _writer = null;
        }
    }

    private sealed class FileLogger(ServerFileLogger provider, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel)) provider.Write(category, logLevel, formatter(state, exception), exception);
        }
    }
}
