using LAP.Models.Domain;

namespace LAP.Models.Abstractions;

public interface ITextGeneration
{
    IAsyncEnumerable<GenerationChunk> GenerateStreamingAsync(
        GenerationRequest request,
        CancellationToken cancellationToken = default
    );
}