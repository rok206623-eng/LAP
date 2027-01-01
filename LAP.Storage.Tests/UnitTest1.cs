using LAP.Core.Chat;
using LAP.Core.Conversations;
using LAP.Storage;
using Microsoft.Data.Sqlite;

namespace LAP.Storage.Tests;

public sealed class SqliteConversationRepositoryTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "LAP.Storage.Tests", Guid.NewGuid().ToString("N"));
    private readonly string _databasePath;

    public SqliteConversationRepositoryTests()
    {
        Directory.CreateDirectory(_directory);
        _databasePath = Path.Combine(_directory, "chat-history.db");
    }

    [Fact]
    public async Task EmptyDatabase_HasNoConversationsAndCanCreateOne()
    {
        var repository = new SqliteConversationRepository(_databasePath);
        Assert.Empty(await repository.GetConversationsAsync());
        Conversation conversation = await repository.CreateConversationAsync("  New conversation  ");
        Assert.Equal("New conversation", conversation.Title);
        Assert.NotEqual(Guid.Empty, conversation.Id);
        Assert.Equal(conversation.CreatedAt, conversation.UpdatedAt);
        Assert.Single(await repository.GetConversationsAsync());
    }

    [Fact]
    public async Task Messages_AreRestoredInStableOrderWithAllRoles()
    {
        var repository = new SqliteConversationRepository(_databasePath);
        Conversation conversation = await repository.CreateConversationAsync("roles");
        StoredChatMessage system = await repository.AddMessageAsync(conversation.Id, ChatRole.System, "system");
        StoredChatMessage user = await repository.AddMessageAsync(conversation.Id, ChatRole.User, "user");
        StoredChatMessage assistant = await repository.AddMessageAsync(conversation.Id, ChatRole.Assistant, "assistant", AssistantGenerationStatus.Complete);
        ConversationWithMessages? restored = await repository.GetConversationAsync(conversation.Id);
        Assert.NotNull(restored);
        Assert.Collection(restored.Messages,
            message => { Assert.Equal(system.Id, message.Id); Assert.Equal(ChatRole.System, message.Role); Assert.Equal(0, message.SequenceNumber); },
            message => { Assert.Equal(user.Id, message.Id); Assert.Equal(ChatRole.User, message.Role); Assert.Equal(1, message.SequenceNumber); },
            message => { Assert.Equal(assistant.Id, message.Id); Assert.Equal(ChatRole.Assistant, message.Role); Assert.Equal(2, message.SequenceNumber); Assert.Equal(AssistantGenerationStatus.Complete, message.GenerationStatus); });
    }

    [Fact]
    public async Task Conversations_AreIsolated_AndDeleteCascadesMessages()
    {
        var repository = new SqliteConversationRepository(_databasePath);
        Conversation first = await repository.CreateConversationAsync("first");
        Conversation second = await repository.CreateConversationAsync("second");
        await repository.AddMessageAsync(first.Id, ChatRole.User, "first message");
        await repository.AddMessageAsync(second.Id, ChatRole.User, "second message");
        Assert.Equal(2, (await repository.GetConversationsAsync()).Count);
        Assert.Equal("first message", (await repository.GetConversationAsync(first.Id))!.Messages.Single().Content);
        Assert.True(await repository.DeleteConversationAsync(first.Id));
        Assert.Null(await repository.GetConversationAsync(first.Id));
        await using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString()))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM StoredChatMessages WHERE ConversationId = $id;";
            command.Parameters.AddWithValue("$id", first.Id.ToString("D"));
            Assert.Equal(0L, (long)(await command.ExecuteScalarAsync())!);
        }
        Assert.Equal("second message", (await repository.GetConversationAsync(second.Id))!.Messages.Single().Content);
    }

    [Theory]
    [InlineData(AssistantGenerationStatus.Cancelled)]
    [InlineData(AssistantGenerationStatus.LimitReached)]
    [InlineData(AssistantGenerationStatus.Failed)]
    public async Task AssistantPartialTextAndStatus_ArePersisted(AssistantGenerationStatus status)
    {
        var repository = new SqliteConversationRepository(_databasePath);
        Conversation conversation = await repository.CreateConversationAsync("partial");
        const string partialText = "received partial text";
        await repository.AddMessageAsync(conversation.Id, ChatRole.Assistant, partialText, status);
        ConversationWithMessages? restored = await repository.GetConversationAsync(conversation.Id);
        Assert.NotNull(restored);
        Assert.Equal(partialText, restored.Messages.Single().Content);
        Assert.Equal(status, restored.Messages.Single().GenerationStatus);
    }

    [Fact]
    public async Task AssistantMessage_CanBeUpdatedWithFinalPartialTextAndStatus()
    {
        var repository = new SqliteConversationRepository(_databasePath);
        Conversation conversation = await repository.CreateConversationAsync("update");
        StoredChatMessage message = await repository.AddMessageAsync(conversation.Id, ChatRole.Assistant, "initial", AssistantGenerationStatus.Failed);
        StoredChatMessage updated = await repository.UpdateAssistantMessageAsync(message.Id, "final partial", AssistantGenerationStatus.Cancelled);
        Assert.Equal("final partial", updated.Content);
        Assert.Equal(AssistantGenerationStatus.Cancelled, updated.GenerationStatus);

        ConversationWithMessages? restored = await repository.GetConversationAsync(conversation.Id);
        Assert.NotNull(restored);
        StoredChatMessage persisted = Assert.Single(restored.Messages);
        Assert.Equal("final partial", persisted.Content);
        Assert.Equal(ChatRole.Assistant, persisted.Role);
        Assert.Equal(AssistantGenerationStatus.Cancelled, persisted.GenerationStatus);
    }

    [Theory]
    [InlineData("InvalidRole", "Complete")]
    [InlineData("99", "Complete")]
    [InlineData("Assistant", "InvalidStatus")]
    [InlineData("Assistant", "99")]
    public async Task ReadingUnknownEnumValues_FailsValidation(string role, string status)
    {
        var repository = new SqliteConversationRepository(_databasePath);
        Conversation conversation = await repository.CreateConversationAsync("invalid-enum");

        await using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
            Pooling = false
        }.ToString()))
        {
            await connection.OpenAsync();
            await using var disableConstraints = connection.CreateCommand();
            disableConstraints.CommandText = "PRAGMA ignore_check_constraints = ON;";
            await disableConstraints.ExecuteNonQueryAsync();

            await using var insert = connection.CreateCommand();
            insert.CommandText = """
                INSERT INTO StoredChatMessages (Id, ConversationId, SequenceNumber, Role, Content, CreatedAtUtc, GenerationStatus)
                VALUES ($id, $conversationId, 0, $role, 'invalid test row', $createdAt, $status);
                """;
            insert.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("D"));
            insert.Parameters.AddWithValue("$conversationId", conversation.Id.ToString("D"));
            insert.Parameters.AddWithValue("$role", role);
            insert.Parameters.AddWithValue("$createdAt", DateTimeOffset.UtcNow.ToString("O"));
            insert.Parameters.AddWithValue("$status", status);
            await insert.ExecuteNonQueryAsync();
        }

        await Assert.ThrowsAsync<InvalidDataException>(() => repository.GetConversationAsync(conversation.Id));
    }

    [Fact]
    public async Task ReopeningRepository_PreservesDatabaseAfterConnectionsClose()
    {
        var first = new SqliteConversationRepository(_databasePath);
        Conversation conversation = await first.CreateConversationAsync("reopen");
        await first.AddMessageAsync(conversation.Id, ChatRole.User, "persisted");
        var reopened = new SqliteConversationRepository(_databasePath);
        ConversationWithMessages? result = await reopened.GetConversationAsync(conversation.Id);
        Assert.NotNull(result);
        Assert.Equal("persisted", result.Messages.Single().Content);
    }

    [Fact]
    public async Task ConcurrentAdds_PreserveUniqueSequenceNumbers()
    {
        var repository = new SqliteConversationRepository(_databasePath);
        Conversation conversation = await repository.CreateConversationAsync("concurrent");
        await Task.WhenAll(Enumerable.Range(0, 12).Select(index => repository.AddMessageAsync(conversation.Id, ChatRole.User, $"message-{index}")));
        ConversationWithMessages? result = await repository.GetConversationAsync(conversation.Id);
        Assert.NotNull(result);
        Assert.Equal(Enumerable.Range(0, 12).Select(value => (long)value), result.Messages.Select(message => message.SequenceNumber));
    }

    [Fact]
    public async Task ConcurrentRepositories_InitializeFreshDatabaseAtomically()
    {
        const int repositoryCount = 8;
        var repositories = Enumerable.Range(0, repositoryCount)
            .Select(_ => new SqliteConversationRepository(_databasePath))
            .ToArray();

        Conversation[] created = await Task.WhenAll(repositories.Select((repository, index) =>
            repository.CreateConversationAsync($"concurrent-{index}")));

        Assert.Equal(repositoryCount, created.Select(conversation => conversation.Id).Distinct().Count());
        foreach (var repository in repositories)
        {
            IReadOnlyList<Conversation> conversations = await repository.GetConversationsAsync();
            Assert.Equal(repositoryCount, conversations.Count);
        }

        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString());
        await connection.OpenAsync();
        await using var schemaCommand = connection.CreateCommand();
        schemaCommand.CommandText = """
            SELECT COUNT(*) FROM sqlite_master
            WHERE type = 'table' AND name IN ('Conversations', 'StoredChatMessages', 'ChatMessageAttachments', 'AgentHistories');
            """;
        Assert.Equal(4L, (long)(await schemaCommand.ExecuteScalarAsync())!);

        await using var versionCommand = connection.CreateCommand();
        versionCommand.CommandText = "PRAGMA user_version;";
        Assert.Equal(3L, (long)(await versionCommand.ExecuteScalarAsync())!);
    }

    [Fact]
    public async Task AgentHistory_IsIsolatedByConversation_AndDeletedWithConversation()
    {
        var repository = new SqliteConversationRepository(_databasePath);
        Conversation first = await repository.CreateConversationAsync("agent-first");
        Conversation second = await repository.CreateConversationAsync("agent-second");
        Assert.Null(await repository.GetAgentHistoryJsonAsync(first.Id));

        await repository.SaveAgentHistoryJsonAsync(first.Id, "[{\"Role\":1}]");
        await repository.SaveAgentHistoryJsonAsync(second.Id, "[{\"Role\":2}]");
        Assert.Equal("[{\"Role\":1}]", await repository.GetAgentHistoryJsonAsync(first.Id));
        Assert.Equal("[{\"Role\":2}]", await repository.GetAgentHistoryJsonAsync(second.Id));

        await repository.SaveAgentHistoryJsonAsync(first.Id, "[{\"Role\":3}]");
        Assert.Equal("[{\"Role\":3}]", await repository.GetAgentHistoryJsonAsync(first.Id));

        Assert.True(await repository.DeleteConversationAsync(first.Id));
        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            repository.SaveAgentHistoryJsonAsync(first.Id, "[]"));
        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            repository.SaveAgentHistoryJsonAsync(Guid.NewGuid(), "[]"));
    }

    [Fact]
    public async Task Attachments_ArePersistedWithMetadata_AndRestoredWithTheirMessage()
    {
        var repository = new SqliteConversationRepository(_databasePath);
        Conversation conversation = await repository.CreateConversationAsync("attachments");
        await repository.AddMessageAsync(conversation.Id, ChatRole.User, "нарисуй 2K");

        ChatMessageAttachmentDraft generated = new(
            "image",
            Path.Combine(_directory, "generated.png"),
            "prompt",
            "negative",
            640,
            360,
            20,
            7,
            42);
        ChatMessageAttachmentDraft upscaled = new(
            "upscaled_image",
            Path.Combine(_directory, "generated-upscaled.png"),
            string.Empty,
            string.Empty,
            2560,
            1440,
            2,
            16,
            -1);

        StoredChatMessage assistant = await repository.AddMessageAsync(
            conversation.Id,
            ChatRole.Assistant,
            "готово: 2560×1440",
            AssistantGenerationStatus.Complete,
            [generated, upscaled]);
        Assert.NotNull(assistant.Attachments);
        Assert.Equal(2, assistant.Attachments!.Count);

        ConversationWithMessages? restored = await repository.GetConversationAsync(conversation.Id);
        Assert.NotNull(restored);
        Assert.Equal(2, restored.Messages.Count);
        Assert.Null(restored.Messages[0].Attachments);

        StoredChatMessage message = restored.Messages[1];
        Assert.Equal("готово: 2560×1440", message.Content);
        Assert.NotNull(message.Attachments);
        Assert.Equal(2, message.Attachments!.Count);

        ChatMessageAttachment restoredGenerated = Assert.Single(
            message.Attachments!,
            attachment => attachment.Kind == "image");
        Assert.Equal(generated.FilePath, restoredGenerated.FilePath);
        Assert.Equal("prompt", restoredGenerated.Prompt);
        Assert.Equal("negative", restoredGenerated.NegativePrompt);
        Assert.Equal(640, restoredGenerated.Width);
        Assert.Equal(360, restoredGenerated.Height);
        Assert.Equal(20, restoredGenerated.Steps);
        Assert.Equal(7, restoredGenerated.CfgScale);
        Assert.Equal(42, restoredGenerated.Seed);
        Assert.Equal(assistant.Id, restoredGenerated.MessageId);

        ChatMessageAttachment restoredUpscaled = Assert.Single(
            message.Attachments!,
            attachment => attachment.Kind == "upscaled_image");
        Assert.Equal(upscaled.FilePath, restoredUpscaled.FilePath);
        Assert.Equal(2560, restoredUpscaled.Width);
        Assert.Equal(1440, restoredUpscaled.Height);
        Assert.Equal(2, restoredUpscaled.Steps);
        Assert.Equal(16, restoredUpscaled.CfgScale);
        Assert.Equal(-1, restoredUpscaled.Seed);
        Assert.Equal(assistant.Id, restoredUpscaled.MessageId);

        Assert.True(await repository.DeleteConversationAsync(conversation.Id));
        await using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString()))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM ChatMessageAttachments;";
            Assert.Equal(0L, (long)(await command.ExecuteScalarAsync())!);
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, recursive: true);
    }
}
