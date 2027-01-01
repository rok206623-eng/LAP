namespace LAP.Models.Domain;

public sealed record GenerationChunk(
    string Content,
    bool IsFinal = false
);