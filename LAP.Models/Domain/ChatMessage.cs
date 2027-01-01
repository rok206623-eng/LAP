namespace LAP.Models.Domain;

public sealed record ChatMessage(
    ChatMessageRole Role,
    string Content
);

public enum ChatMessageRole
{
    System,
    User,
    Assistant
}