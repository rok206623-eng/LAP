namespace LAP.Core.Logging;

public interface ILapLogger
{
    void Log(
        LapLogLevel level,
        string message,
        Exception? exception = null
    );

    void Debug(string message);

    void Information(string message);

    void Warning(string message);

    void Error(string message, Exception? exception = null);

    void Critical(string message, Exception? exception = null);
}