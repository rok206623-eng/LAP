namespace LAP.Core.Conversations;

/// <summary>Вложение сообщения чата: изображение, сохранённое на диск, и его метаданные.</summary>
public sealed record ChatMessageAttachment(
    Guid Id,
    Guid MessageId,
    string Kind,
    string FilePath,
    string Prompt,
    string NegativePrompt,
    int Width,
    int Height,
    int Steps,
    double CfgScale,
    long Seed,
    DateTimeOffset CreatedAtUtc)
{
    /// <summary>Данные вложения для повторного сохранения в сообщении.</summary>
    public ChatMessageAttachmentDraft ToDraft() => new(
        Kind, FilePath, Prompt, NegativePrompt, Width, Height, Steps, CfgScale, Seed);
}

/// <summary>Новое вложение для сохранения вместе с сообщением.</summary>
public sealed record ChatMessageAttachmentDraft(
    string Kind,
    string FilePath,
    string Prompt,
    string NegativePrompt,
    int Width,
    int Height,
    int Steps,
    double CfgScale,
    long Seed);
