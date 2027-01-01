namespace LAP.Models.Resources;

/// <summary>Resource-relevant information read from the GGUF metadata section.</summary>
/// <param name="MetadataReadComplete">
/// True only when the header and all declared metadata entries were consumed and validated.
/// Tensor descriptors and weights are not read or validated by this reader.
/// </param>
public sealed record ModelResourceInfo(
    string FilePath,
    long FileSizeBytes,
    string? Architecture,
    ulong? ParameterCount,
    uint? ContextLength,
    uint? LayerCount,
    IReadOnlyDictionary<string, object?> Metadata,
    bool MetadataReadComplete,
    IReadOnlyList<string> Warnings);
