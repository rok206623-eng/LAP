namespace LAP.Models.Domain;

public sealed class ModelLaunchOptions
{
    public required string ModelPath { get; init; }

    public int ContextSize { get; init; } = 4096;

    public int Threads { get; init; } = 4;
}