namespace LAP.Core.Conversations;

public interface IConversationRepository
{
    Task<Conversation> CreateConversationAsync(
        string title,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<Conversation>> GetConversationsAsync(
        CancellationToken cancellationToken = default);

    Task<bool> UpdateConversationTitleAsync(
        Guid conversationId,
        string title,
        CancellationToken cancellationToken = default);

    Task<ConversationWithMessages?> GetConversationAsync(
        Guid conversationId,
        CancellationToken cancellationToken = default);

    Task<StoredChatMessage> AddMessageAsync(
        Guid conversationId,
        LAP.Core.Chat.ChatRole role,
        string content,
        AssistantGenerationStatus? generationStatus = null,
        IReadOnlyList<ChatMessageAttachmentDraft>? attachments = null,
        CancellationToken cancellationToken = default);

    Task<StoredChatMessage> UpdateAssistantMessageAsync(
        Guid messageId,
        string content,
        AssistantGenerationStatus generationStatus,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Меняет текст сообщения пользователя и удаляет все следующие сообщения
    /// разговора вместе с их вложениями. Сохранение истории Agent выполняется
    /// в той же транзакции, если передан JSON.
    /// </summary>
    Task UpdateUserMessageAsync(
        Guid conversationId,
        Guid messageId,
        string content,
        string? agentHistoryJson = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Удаляет все сообщения разговора с номером больше указанного вместе с их
    /// вложениями. Сохранение истории Agent выполняется в той же транзакции,
    /// если передан JSON.
    /// </summary>
    Task RemoveMessagesAfterAsync(
        Guid conversationId,
        long sequenceNumber,
        string? agentHistoryJson = null,
        CancellationToken cancellationToken = default);

    Task<bool> DeleteConversationAsync(
        Guid conversationId,
        CancellationToken cancellationToken = default);

    Task<string?> GetAgentHistoryJsonAsync(
        Guid conversationId,
        CancellationToken cancellationToken = default);

    Task SaveAgentHistoryJsonAsync(
        Guid conversationId,
        string historyJson,
        CancellationToken cancellationToken = default);
}
