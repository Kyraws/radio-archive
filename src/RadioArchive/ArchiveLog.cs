namespace RadioArchive;

internal sealed class ArchiveLog(string directory) : ILoggerProvider
{
    private readonly object sync = new();
    private readonly string path = Path.Combine(directory, "archive.log");

    public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);
    public void Dispose() { }

    private sealed class Logger(ArchiveLog owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel is >= LogLevel.Information and < LogLevel.None;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
                return;
            lock (owner.sync)
            {
                try
                {
                    if (File.Exists(owner.path) && new FileInfo(owner.path).Length >= 1024 * 1024)
                        File.Move(owner.path, owner.path + ".previous", overwrite: true);
                    var message = formatter(state, exception);
                    File.AppendAllText(owner.path, $"{DateTimeOffset.UtcNow:O} {logLevel} {category} {message}{Environment.NewLine}");
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Console.Error.WriteLine("Cannot write the archive log: " + ex.Message);
                }
            }
        }
    }
}
