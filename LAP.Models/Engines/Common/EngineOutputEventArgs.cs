namespace LAP.Models.Engines.Common;

public sealed class EngineOutputEventArgs : EventArgs
{
    public string Message { get; }
    public bool IsError { get; }

    public EngineOutputEventArgs(string message, bool isError)
    {
        Message = message;
        IsError = isError;
    }
}