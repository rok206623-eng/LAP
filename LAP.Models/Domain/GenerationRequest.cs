namespace LAP.Models.Domain;

public sealed class GenerationRequest
{
    public required IReadOnlyList<ChatMessage> Messages { get; init; }

    public int MaxTokens { get; init; } = 512;

    public float Temperature { get; init; } = 0.7f;

    public float TopP { get; init; } = 0.9f;
}