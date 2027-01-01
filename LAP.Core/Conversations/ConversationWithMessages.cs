namespace LAP.Core.Conversations;

public sealed record ConversationWithMessages(
    Conversation Conversation,
    IReadOnlyList<StoredChatMessage> Messages);
