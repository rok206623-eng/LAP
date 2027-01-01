using LAP.Core.Chat;
using LAP.Core.Conversations;
using LAP.Storage;

namespace LAP.Storage.Tests;

public sealed class ChatHistoryRewriteTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "LAP.Storage.Tests", Guid.NewGuid().ToString("N"));
    private readonly string _databasePath;

    public ChatHistoryRewriteTests()
    {
        Directory.CreateDirectory(_directory);
        _databasePath = Path.Combine(_directory, "chat-history.db");
    }

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch { }
    }

    private static ChatMessageAttachmentDraft ImageDraft(string name) =>
        new("image", Path.Combine("images", name), "prompt", string.Empty, 512, 512, 8, 7.0, 42);

    [Fact]
    public async Task UpdateUserMessage_TruncatesFollowingMessagesAndAttachments_AndPersists()
    {
        var repository = new SqliteConversationRepository(_databasePath);
        Conversation conversation = await repository.CreateConversationAsync("edit");
        StoredChatMessage firstUser = await repository.AddMessageAsync(conversation.Id, ChatRole.User, "первый вопрос");
        StoredChatMessage firstAnswer = await repository.AddMessageAsync(
            conversation.Id, ChatRole.Assistant, "первый ответ", AssistantGenerationStatus.Complete,
            new[] { ImageDraft("first.png") });
        await repository.AddMessageAsync(conversation.Id, ChatRole.User, "второй вопрос");
        await repository.AddMessageAsync(
            conversation.Id, ChatRole.Assistant, "второй ответ", AssistantGenerationStatus.Complete,
            new[] { ImageDraft("second.png") });

        await repository.UpdateUserMessageAsync(
            conversation.Id, firstUser.Id, "исправленный первый вопрос", "{\"Version\":2,\"Fragments\":[]}");

        var reopened = new SqliteConversationRepository(_databasePath);
        ConversationWithMessages? restored = await reopened.GetConversationAsync(conversation.Id);
        Assert.NotNull(restored);
        StoredChatMessage onlyUser = Assert.Single(restored.Messages);
        Assert.Equal(firstUser.Id, onlyUser.Id);
        Assert.Equal("исправленный первый вопрос", onlyUser.Content);
        Assert.Equal(0, onlyUser.SequenceNumber);
        Assert.Equal("{\"Version\":2,\"Fragments\":[]}",
            await reopened.GetAgentHistoryJsonAsync(conversation.Id));
        Assert.NotEqual(firstAnswer.Id, Guid.Empty);

        StoredChatMessage newAnswer = await repository.AddMessageAsync(
            conversation.Id, ChatRole.Assistant, "новый ответ", AssistantGenerationStatus.Complete);
        Assert.Equal(1, newAnswer.SequenceNumber);
        restored = await reopened.GetConversationAsync(conversation.Id);
        Assert.Collection(restored!.Messages,
            message => Assert.Equal("исправленный первый вопрос", message.Content),
            message => Assert.Equal("новый ответ", message.Content));
        Assert.Null(restored.Messages[1].Attachments);
    }

    [Fact]
    public async Task RemoveMessagesAfter_PreservesEarlierTurnWithAttachments_AndSkipsAttachmentRows()
    {
        var repository = new SqliteConversationRepository(_databasePath);
        Conversation conversation = await repository.CreateConversationAsync("regenerate");
        StoredChatMessage firstUser = await repository.AddMessageAsync(conversation.Id, ChatRole.User, "запрос");
        await repository.AddMessageAsync(
            conversation.Id, ChatRole.Assistant, "старый ответ", AssistantGenerationStatus.Complete,
            new[] { ImageDraft("old.png"), new ChatMessageAttachmentDraft("music", "music/old.mp3", "model", string.Empty, 0, 0, 0, 0, 0) });
        StoredChatMessage nextUser = await repository.AddMessageAsync(conversation.Id, ChatRole.User, "следующий запрос");
        await repository.AddMessageAsync(conversation.Id, ChatRole.Assistant, "следующий ответ", AssistantGenerationStatus.Complete);

        await repository.RemoveMessagesAfterAsync(conversation.Id, firstUser.SequenceNumber, null);

        var reopened = new SqliteConversationRepository(_databasePath);
        ConversationWithMessages? restored = await reopened.GetConversationAsync(conversation.Id);
        Assert.NotNull(restored);
        StoredChatMessage onlyUser = Assert.Single(restored.Messages);
        Assert.Equal(firstUser.Id, onlyUser.Id);
        Assert.Equal("запрос", onlyUser.Content);
        Assert.True(nextUser.SequenceNumber > firstUser.SequenceNumber);

        StoredChatMessage regenerated = await repository.AddMessageAsync(
            conversation.Id, ChatRole.Assistant, "новый ответ", AssistantGenerationStatus.Complete);
        Assert.Equal(1, regenerated.SequenceNumber);
        Assert.Null((await reopened.GetConversationAsync(conversation.Id))!.Messages[1].Attachments);
    }

    [Fact]
    public async Task UpdateUserMessage_OnSecondTurn_KeepsFirstTurnAndItsAttachments()
    {
        var repository = new SqliteConversationRepository(_databasePath);
        Conversation conversation = await repository.CreateConversationAsync("second");
        await repository.AddMessageAsync(conversation.Id, ChatRole.User, "первый вопрос");
        StoredChatMessage firstAnswer = await repository.AddMessageAsync(
            conversation.Id, ChatRole.Assistant, "первый ответ", AssistantGenerationStatus.Complete,
            new[] { ImageDraft("keep.png") });
        StoredChatMessage secondUser = await repository.AddMessageAsync(conversation.Id, ChatRole.User, "второй вопрос");
        await repository.AddMessageAsync(
            conversation.Id, ChatRole.Assistant, "второй ответ", AssistantGenerationStatus.Complete,
            new[] { ImageDraft("drop.png") });

        await repository.UpdateUserMessageAsync(conversation.Id, secondUser.Id, "исправленный второй вопрос");

        var reopened = new SqliteConversationRepository(_databasePath);
        ConversationWithMessages? restored = await reopened.GetConversationAsync(conversation.Id);
        Assert.NotNull(restored);
        Assert.Collection(restored.Messages,
            message => Assert.Equal("первый вопрос", message.Content),
            message =>
            {
                Assert.Equal(firstAnswer.Id, message.Id);
                Assert.Equal("keep.png", Path.GetFileName(Assert.Single(message.Attachments!).FilePath));
            },
            message =>
            {
                Assert.Equal(secondUser.Id, message.Id);
                Assert.Equal("исправленный второй вопрос", message.Content);
            });
    }

    [Fact]
    public async Task RewriteMethods_RejectAssistantMessageAndMissingConversationWithoutChanges()
    {
        var repository = new SqliteConversationRepository(_databasePath);
        Conversation conversation = await repository.CreateConversationAsync("errors");
        StoredChatMessage user = await repository.AddMessageAsync(conversation.Id, ChatRole.User, "вопрос");
        StoredChatMessage assistant = await repository.AddMessageAsync(
            conversation.Id, ChatRole.Assistant, "ответ", AssistantGenerationStatus.Complete);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            repository.UpdateUserMessageAsync(conversation.Id, assistant.Id, "нельзя"));
        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            repository.RemoveMessagesAfterAsync(Guid.NewGuid(), user.SequenceNumber, null));

        ConversationWithMessages? restored = await repository.GetConversationAsync(conversation.Id);
        Assert.NotNull(restored);
        Assert.Collection(restored.Messages,
            message => Assert.Equal("вопрос", message.Content),
            message => Assert.Equal("ответ", message.Content));
    }

    [Fact]
    public async Task RemoveMessagesAfter_PreservesAgentHistoryFragmentsOfEarlierTurns()
    {
        var repository = new SqliteConversationRepository(_databasePath);
        Conversation conversation = await repository.CreateConversationAsync("agent");
        StoredChatMessage firstUser = await repository.AddMessageAsync(conversation.Id, ChatRole.User, "старый запрос");
        await repository.AddMessageAsync(conversation.Id, ChatRole.Assistant, "старый ответ", AssistantGenerationStatus.Complete);
        StoredChatMessage secondUser = await repository.AddMessageAsync(conversation.Id, ChatRole.User, "новый запрос");
        await repository.AddMessageAsync(conversation.Id, ChatRole.Assistant, "новый ответ", AssistantGenerationStatus.Complete);
        const string keptHistory = "{\"Version\":2,\"Fragments\":[{\"UserMessageId\":\"11111111-1111-1111-1111-111111111111\",\"Messages\":[]}]}";
        await repository.SaveAgentHistoryJsonAsync(conversation.Id, keptHistory);

        await repository.RemoveMessagesAfterAsync(conversation.Id, secondUser.SequenceNumber, keptHistory);

        Assert.Equal(keptHistory, await repository.GetAgentHistoryJsonAsync(conversation.Id));
        ConversationWithMessages? restored = await repository.GetConversationAsync(conversation.Id);
        Assert.Equal(3, restored!.Messages.Count);
        Assert.Equal(firstUser.Id, restored.Messages[0].Id);
    }
}
