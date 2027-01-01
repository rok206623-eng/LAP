using LAP.Core.Conversations;

namespace LAP.Core.Chat;

/// <summary>
/// Тип содержимого сообщения. Позволяет хранить текст, разметку, код,
/// изображения, файлы и результаты инструментов.
/// </summary>
public enum ChatContentKind
{
    Text,
    Markdown,
    Code,
    Image,
    File,
    ToolResult
}

/// <summary>
/// Полное сообщение чата: содержимое, позиция в истории и метаданные хранения.
/// Не зависит от UI и от Agent.
/// </summary>
public sealed record ChatMessage(
    ChatRole Role,
    string Content,
    IReadOnlyList<ChatMessageAttachmentDraft>? Attachments = null,
    Guid? Id = null,
    Guid? ConversationId = null,
    long? SequenceNumber = null,
    DateTimeOffset? CreatedAt = null,
    AssistantGenerationStatus? GenerationStatus = null,
    ChatContentKind Kind = ChatContentKind.Text,
    string? ToolCallId = null,
    string? ToolName = null,
    bool? ToolFailed = null);
