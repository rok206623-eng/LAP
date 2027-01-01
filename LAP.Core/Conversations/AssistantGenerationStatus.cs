namespace LAP.Core.Conversations;

public enum AssistantGenerationStatus
{
    /// <summary>Ответ ещё создаётся и не сохранён.</summary>
    InProgress,

    Complete,
    Cancelled,
    LimitReached,
    Failed
}
