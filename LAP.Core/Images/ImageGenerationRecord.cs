namespace LAP.Core.Images;

public sealed record ImageGenerationRecord(
    Guid Id,
    DateTimeOffset CreatedAtUtc,
    string ModelPath,
    string Prompt,
    string NegativePrompt,
    int Width,
    int Height,
    int Steps,
    double CfgScale,
    long Seed,
    int Count,
    string ExecutablePath,
    string OutputDirectory,
    IReadOnlyList<string> ResultPaths,
    bool Success,
    string? ErrorMessage);