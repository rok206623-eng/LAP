
using LAP.Core.Chat;

namespace LAP.Models.Engines.Api;

public interface IInferenceApiClient
{
    Task<IReadOnlyList<string>> GetModelsAsync(
        Uri serverAddress,
        CancellationToken cancellationToken = default);

    Task<string> CompleteAsync(
        Uri serverAddress,
        string model,
        IReadOnlyList<ChatMessage> messages,
        int maxTokens,
        CancellationToken cancellationToken = default);

    IAsyncEnumerable<string> CompleteStreamingAsync(
        Uri serverAddress,
        string model,
        IReadOnlyList<ChatMessage> messages,
        int maxTokens,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// То же потоковое завершение, но каждое событие несёт и реальную статистику
    /// сервера (токены и скорость), если он её присылает.
    /// </summary>
    IAsyncEnumerable<InferenceStreamUpdate> CompleteStreamingWithStatsAsync(
        Uri serverAddress,
        string model,
        IReadOnlyList<ChatMessage> messages,
        int maxTokens,
        CancellationToken cancellationToken = default);
}
