namespace LAP.Models.Images;

public sealed record ImageGenerationRequest(
    string ModelPath,
    string Prompt,
    string NegativePrompt,
    int Width,
    int Height,
    int Steps,
    double CfgScale,
    long Seed,
    int Count,
    string SamplingMethod,
    string OutputDirectory,
    string ExecutablePath = "",
    string ReferenceImagePath = "",
    string ExtraArguments = "");
