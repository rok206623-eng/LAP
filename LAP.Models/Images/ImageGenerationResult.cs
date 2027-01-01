namespace LAP.Models.Images;

public sealed record ImageGenerationResult(
    IReadOnlyList<string> ImagePaths,
    string? Error,
    bool Cancelled);
