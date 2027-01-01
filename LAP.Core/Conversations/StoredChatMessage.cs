using LAP.Core.Chat;

namespace LAP.Core.Conversations;

public sealed record StoredChatMessage(
    Guid Id,
    Guid ConversationId,
    long SequenceNumber,
    ChatRole Role,
    string Content,
    DateTimeOffset CreatedAt,
    AssistantGenerationStatus? GenerationStatus = null,
    IReadOnlyList<ChatMessageAttachment>? Attachments = null)
{
    /// <summary>Преобразует строку хранения в единое сообщение чата.</summary>
    public ChatMessage ToChatMessage() => new(
        Role,
        Content,
        Attachments is { Count: > 0 } ? Attachments.Select(attachment => attachment.ToDraft()).ToArray() : null,
        Id,
        ConversationId,
        SequenceNumber,
        CreatedAt,
        GenerationStatus);
}
