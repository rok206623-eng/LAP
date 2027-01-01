using LAP.Core.Chat;

namespace LAP.Context.Preparation;

public sealed record ContextPreparationResult(
    bool IsSuccessful,
    IReadOnlyList<ChatMessage> Messages,
    int PromptTokens,
    int AvailablePromptTokens,
    int DroppedMessageCount,
    int TokenCountCalls,
    string? Error);
