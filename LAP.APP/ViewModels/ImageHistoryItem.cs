namespace LAP.APP.ViewModels;

public sealed class ImageHistoryItem
{
    public Guid Id { get; init; }
    public string Prompt { get; init; } = string.Empty;
    public string ModelName { get; init; } = string.Empty;
    public string GenerationTime { get; init; } = string.Empty;
    public string ThumbnailPath { get; init; } = string.Empty;
    public string OutputDirectory { get; init; } = string.Empty;
    public IReadOnlyList<string> ResultPaths { get; init; } = Array.Empty<string>();
    public string ExecutablePath { get; init; } = string.Empty;
    public string ModelPath { get; init; } = string.Empty;
    public string NegativePrompt { get; init; } = string.Empty;
    public int Width { get; init; }
    public int Height { get; init; }
    public int Steps { get; init; }
    public double CfgScale { get; init; }
    public long Seed { get; init; }
    public int Count { get; init; }
}