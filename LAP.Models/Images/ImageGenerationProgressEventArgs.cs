namespace LAP.Models.Images;

public sealed class ImageGenerationProgressEventArgs(int completed, int total, string message) : EventArgs
{
    public int Completed { get; } = completed;
    public int Total { get; } = total;
    public string Message { get; } = message;
}
