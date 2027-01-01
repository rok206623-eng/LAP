namespace LAP.Models.Engines.Common;

public sealed class EngineLaunchOptions
{
    public required string ExecutablePath { get; init; }
    public required string ModelPath { get; init; }

    public string Host { get; init; } = "127.0.0.1";
    public int Port { get; init; } = 8080;

    public int ContextSize { get; init; } = 16384;
    public int GpuLayers { get; init; } = 99;

    public IReadOnlyList<string> AdditionalArguments { get; init; }
        = Array.Empty<string>();
}
