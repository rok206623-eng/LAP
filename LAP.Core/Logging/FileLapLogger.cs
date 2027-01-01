using System.Text;

namespace LAP.Core.Logging;

public sealed class FileLapLogger : ILapLogger
{
    private readonly string _logDirectory;
    private readonly object _lock = new();

    public FileLapLogger(string? logDirectory = null)
    {
        _logDirectory = logDirectory ??
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "LAP",
                "Logs"
            );

        Directory.CreateDirectory(_logDirectory);
    }

    public void Log(
        LapLogLevel level,
        string message,
        Exception? exception = null)
    {
        ArgumentNullException.ThrowIfNull(message);

        string fileName = $"lap-{DateTime.Now:yyyy-MM-dd}.log";
        string filePath = Path.Combine(_logDirectory, fileName);

        var entry = new StringBuilder();

        entry.Append('[')
            .Append(DateTimeOffset.Now.ToString("O"))
            .Append("] [")
            .Append(level)
            .Append("] ")
            .AppendLine(message);

        if (exception is not null)
        {
            entry.AppendLine(exception.ToString());
        }

        lock (_lock)
        {
            File.AppendAllText(
                filePath,
                entry.ToString(),
                Encoding.UTF8
            );
        }
    }

    public void Debug(string message) =>
        Log(LapLogLevel.Debug, message);

    public void Information(string message) =>
        Log(LapLogLevel.Information, message);

    public void Warning(string message) =>
        Log(LapLogLevel.Warning, message);

    public void Error(string message, Exception? exception = null) =>
        Log(LapLogLevel.Error, message, exception);

    public void Critical(string message, Exception? exception = null) =>
        Log(LapLogLevel.Critical, message, exception);
}