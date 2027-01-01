using System.Globalization;
using LAP.Core.Chat;
using LAP.Core.Conversations;
using Microsoft.Data.Sqlite;

namespace LAP.Storage;

public sealed class SqliteConversationRepository : IConversationRepository
{
    private const int SchemaVersion = 3;
    private static readonly SemaphoreSlim InitializationGate = new(1, 1);
    private readonly string _databasePath;
    private readonly string _connectionString;
    private bool _initialized;

    public SqliteConversationRepository(string? databasePath = null)
    {
        _databasePath = Path.GetFullPath(databasePath ?? GetDefaultDatabasePath());
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            ForeignKeys = true,
            DefaultTimeout = 30,
            Pooling = false
        }.ToString();
    }

    public static string GetDefaultDatabasePath() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LAP", "chat-history.db");

    public async Task<Conversation> CreateConversationAsync(string title, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        var conversation = new Conversation(Guid.NewGuid(), title.Trim(), now, now);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = connection.BeginTransaction(deferred: false);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT INTO Conversations (Id, Title, CreatedAtUtc, UpdatedAtUtc) VALUES ($id, $title, $created, $updated);";
        command.Parameters.AddWithValue("$id", conversation.Id.ToString("D"));
        command.Parameters.AddWithValue("$title", conversation.Title);
        command.Parameters.AddWithValue("$created", FormatTimestamp(now));
        command.Parameters.AddWithValue("$updated", FormatTimestamp(now));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return conversation;
    }

    public async Task<bool> UpdateConversationTitleAsync(Guid conversationId, string title, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE Conversations SET Title = $title, UpdatedAtUtc = $updated WHERE Id = $id;";
        command.Parameters.AddWithValue("$title", title.Trim());
        command.Parameters.AddWithValue("$updated", FormatTimestamp(DateTimeOffset.UtcNow));
        command.Parameters.AddWithValue("$id", conversationId.ToString("D"));
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) > 0;
    }

    public async Task<IReadOnlyList<Conversation>> GetConversationsAsync(CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Id, Title, CreatedAtUtc, UpdatedAtUtc FROM Conversations ORDER BY UpdatedAtUtc DESC, Id;";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var result = new List<Conversation>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            result.Add(ReadConversation(reader));
        return result;
    }

    public async Task<ConversationWithMessages?> GetConversationAsync(Guid conversationId, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT c.Id, c.Title, c.CreatedAtUtc, c.UpdatedAtUtc,
                   m.Id, m.ConversationId, m.SequenceNumber, m.Role, m.Content, m.CreatedAtUtc, m.GenerationStatus
            FROM Conversations c LEFT JOIN StoredChatMessages m ON m.ConversationId = c.Id
            WHERE c.Id = $id ORDER BY m.SequenceNumber;
            """;
        command.Parameters.AddWithValue("$id", conversationId.ToString("D"));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            return null;
        var conversation = new Conversation(Guid.Parse(reader.GetString(0)), reader.GetString(1), ParseTimestamp(reader.GetString(2)), ParseTimestamp(reader.GetString(3)));
        var messages = new List<StoredChatMessage>();
        do
        {
            if (!reader.IsDBNull(4))
                messages.Add(new StoredChatMessage(Guid.Parse(reader.GetString(4)), Guid.Parse(reader.GetString(5)), reader.GetInt64(6), ParseRole(reader.GetString(7)), reader.GetString(8), ParseTimestamp(reader.GetString(9)), reader.IsDBNull(10) ? null : ParseStatus(reader.GetString(10))));
        } while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false));

        var attachmentsByMessage = new Dictionary<Guid, List<ChatMessageAttachment>>();
        await using (var attachmentCommand = connection.CreateCommand())
        {
            attachmentCommand.CommandText = """
                SELECT a.Id, a.MessageId, a.Kind, a.FilePath, a.Prompt, a.NegativePrompt, a.Width, a.Height, a.Steps, a.CfgScale, a.Seed, a.CreatedAtUtc
                FROM ChatMessageAttachments a
                INNER JOIN StoredChatMessages m ON m.Id = a.MessageId
                WHERE m.ConversationId = $id
                ORDER BY a.CreatedAtUtc, a.Id;
                """;
            attachmentCommand.Parameters.AddWithValue("$id", conversationId.ToString("D"));
            await using var attachmentReader = await attachmentCommand.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await attachmentReader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                Guid messageId = Guid.Parse(attachmentReader.GetString(1));
                if (!attachmentsByMessage.TryGetValue(messageId, out List<ChatMessageAttachment>? list))
                {
                    list = new List<ChatMessageAttachment>();
                    attachmentsByMessage[messageId] = list;
                }

                list.Add(new ChatMessageAttachment(
                    Guid.Parse(attachmentReader.GetString(0)),
                    messageId,
                    attachmentReader.GetString(2),
                    attachmentReader.GetString(3),
                    attachmentReader.GetString(4),
                    attachmentReader.GetString(5),
                    attachmentReader.GetInt32(6),
                    attachmentReader.GetInt32(7),
                    attachmentReader.GetInt32(8),
                    attachmentReader.GetDouble(9),
                    attachmentReader.GetInt64(10),
                    ParseTimestamp(attachmentReader.GetString(11))));
            }
        }

        StoredChatMessage[] messagesWithAttachments = messages
            .Select(message => attachmentsByMessage.TryGetValue(message.Id, out List<ChatMessageAttachment>? list)
                ? message with { Attachments = list }
                : message)
            .ToArray();
        return new ConversationWithMessages(conversation, messagesWithAttachments);
    }

    public async Task<StoredChatMessage> AddMessageAsync(Guid conversationId, ChatRole role, string content, AssistantGenerationStatus? generationStatus = null, IReadOnlyList<ChatMessageAttachmentDraft>? attachments = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        ValidateMessageMetadata(role, generationStatus);
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        Guid messageId = Guid.NewGuid();
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = connection.BeginTransaction(deferred: false);
        await using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO StoredChatMessages (Id, ConversationId, SequenceNumber, Role, Content, CreatedAtUtc, GenerationStatus)
                SELECT $id, c.Id, COALESCE((SELECT MAX(SequenceNumber) + 1 FROM StoredChatMessages WHERE ConversationId = c.Id), 0), $role, $content, $created, $status
                FROM Conversations c WHERE c.Id = $conversationId;
                """;
            command.Parameters.AddWithValue("$id", messageId.ToString("D"));
            command.Parameters.AddWithValue("$conversationId", conversationId.ToString("D"));
            command.Parameters.AddWithValue("$role", role.ToString());
            command.Parameters.AddWithValue("$content", content);
            command.Parameters.AddWithValue("$created", FormatTimestamp(now));
            command.Parameters.AddWithValue("$status", generationStatus is { } status ? status.ToString() : DBNull.Value);
            if (await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 0)
                throw new KeyNotFoundException($"Conversation '{conversationId}' was not found.");
        }
        long sequenceNumber;
        await using (var read = connection.CreateCommand())
        {
            read.Transaction = transaction;
            read.CommandText = "SELECT SequenceNumber FROM StoredChatMessages WHERE Id = $id;";
            read.Parameters.AddWithValue("$id", messageId.ToString("D"));
            sequenceNumber = Convert.ToInt64(await read.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture);
        }

        var savedAttachments = new List<ChatMessageAttachment>();
        if (attachments is { Count: > 0 })
        {
            foreach (ChatMessageAttachmentDraft draft in attachments)
            {
                ArgumentNullException.ThrowIfNull(draft);
                if (string.IsNullOrWhiteSpace(draft.Kind) || string.IsNullOrWhiteSpace(draft.FilePath))
                    throw new ArgumentException("Attachment kind and path are required.", nameof(attachments));

                var attachment = new ChatMessageAttachment(
                    Guid.NewGuid(),
                    messageId,
                    draft.Kind,
                    draft.FilePath,
                    draft.Prompt ?? string.Empty,
                    draft.NegativePrompt ?? string.Empty,
                    draft.Width,
                    draft.Height,
                    draft.Steps,
                    draft.CfgScale,
                    draft.Seed,
                    now);

                await using var attachmentInsert = connection.CreateCommand();
                attachmentInsert.Transaction = transaction;
                attachmentInsert.CommandText = """
                    INSERT INTO ChatMessageAttachments (Id, MessageId, Kind, FilePath, Prompt, NegativePrompt, Width, Height, Steps, CfgScale, Seed, CreatedAtUtc)
                    VALUES ($id, $messageId, $kind, $filePath, $prompt, $negativePrompt, $width, $height, $steps, $cfgScale, $seed, $created);
                    """;
                attachmentInsert.Parameters.AddWithValue("$id", attachment.Id.ToString("D"));
                attachmentInsert.Parameters.AddWithValue("$messageId", messageId.ToString("D"));
                attachmentInsert.Parameters.AddWithValue("$kind", attachment.Kind);
                attachmentInsert.Parameters.AddWithValue("$filePath", attachment.FilePath);
                attachmentInsert.Parameters.AddWithValue("$prompt", attachment.Prompt);
                attachmentInsert.Parameters.AddWithValue("$negativePrompt", attachment.NegativePrompt);
                attachmentInsert.Parameters.AddWithValue("$width", attachment.Width);
                attachmentInsert.Parameters.AddWithValue("$height", attachment.Height);
                attachmentInsert.Parameters.AddWithValue("$steps", attachment.Steps);
                attachmentInsert.Parameters.AddWithValue("$cfgScale", attachment.CfgScale);
                attachmentInsert.Parameters.AddWithValue("$seed", attachment.Seed);
                attachmentInsert.Parameters.AddWithValue("$created", FormatTimestamp(attachment.CreatedAtUtc));
                await attachmentInsert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                savedAttachments.Add(attachment);
            }
        }

        await using (var touch = connection.CreateCommand())
        {
            touch.Transaction = transaction;
            touch.CommandText = "UPDATE Conversations SET UpdatedAtUtc = $updated WHERE Id = $id;";
            touch.Parameters.AddWithValue("$updated", FormatTimestamp(now));
            touch.Parameters.AddWithValue("$id", conversationId.ToString("D"));
            await touch.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new StoredChatMessage(
            messageId,
            conversationId,
            sequenceNumber,
            role,
            content,
            now,
            generationStatus,
            savedAttachments.Count == 0 ? null : savedAttachments);
    }

    public async Task<StoredChatMessage> UpdateAssistantMessageAsync(Guid messageId, string content, AssistantGenerationStatus generationStatus, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (!Enum.IsDefined(generationStatus)) throw new ArgumentOutOfRangeException(nameof(generationStatus));
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = connection.BeginTransaction(deferred: false);
        await using (var update = connection.CreateCommand())
        {
            update.Transaction = transaction;
            update.CommandText = "UPDATE StoredChatMessages SET Content = $content, GenerationStatus = $status WHERE Id = $id AND Role = $assistant;";
            update.Parameters.AddWithValue("$content", content);
            update.Parameters.AddWithValue("$status", generationStatus.ToString());
            update.Parameters.AddWithValue("$id", messageId.ToString("D"));
            update.Parameters.AddWithValue("$assistant", ChatRole.Assistant.ToString());
            if (await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 0)
                throw new KeyNotFoundException($"Assistant message '{messageId}' was not found.");
        }
        StoredChatMessage result;
        await using (var read = connection.CreateCommand())
        {
            read.Transaction = transaction;
            read.CommandText = "SELECT Id, ConversationId, SequenceNumber, Role, Content, CreatedAtUtc, GenerationStatus FROM StoredChatMessages WHERE Id = $id;";
            read.Parameters.AddWithValue("$id", messageId.ToString("D"));
            await using var reader = await read.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) throw new InvalidOperationException("Updated message not found.");
            result = ReadMessage(reader);
        }
        await using (var touch = connection.CreateCommand())
        {
            touch.Transaction = transaction;
            touch.CommandText = "UPDATE Conversations SET UpdatedAtUtc = $updated WHERE Id = $id;";
            touch.Parameters.AddWithValue("$updated", FormatTimestamp(DateTimeOffset.UtcNow));
            touch.Parameters.AddWithValue("$id", result.ConversationId.ToString("D"));
            await touch.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return result;
    }

    public async Task UpdateUserMessageAsync(Guid conversationId, Guid messageId, string content, string? agentHistoryJson = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);

        long sequenceNumber;
        string role;
        await using (SqliteCommand read = connection.CreateCommand())
        {
            read.Transaction = transaction;
            read.CommandText = "SELECT SequenceNumber, Role FROM StoredChatMessages WHERE Id = $id AND ConversationId = $conversationId;";
            read.Parameters.AddWithValue("$id", messageId.ToString("D"));
            read.Parameters.AddWithValue("$conversationId", conversationId.ToString("D"));
            await using SqliteDataReader reader = await read.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                throw new KeyNotFoundException($"Message '{messageId}' was not found.");
            sequenceNumber = reader.GetInt64(0);
            role = reader.GetString(1);
        }

        if (!string.Equals(role, ChatRole.User.ToString(), StringComparison.Ordinal))
            throw new InvalidOperationException("Only user messages can be edited.");

        await using (SqliteCommand update = connection.CreateCommand())
        {
            update.Transaction = transaction;
            update.CommandText = "UPDATE StoredChatMessages SET Content = $content WHERE Id = $id AND Role = $user;";
            update.Parameters.AddWithValue("$content", content);
            update.Parameters.AddWithValue("$id", messageId.ToString("D"));
            update.Parameters.AddWithValue("$user", ChatRole.User.ToString());
            if (await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 0)
                throw new KeyNotFoundException($"User message '{messageId}' was not found.");
        }

        await using (SqliteCommand delete = connection.CreateCommand())
        {
            delete.Transaction = transaction;
            delete.CommandText = "DELETE FROM StoredChatMessages WHERE ConversationId = $conversationId AND SequenceNumber > $sequenceNumber;";
            delete.Parameters.AddWithValue("$conversationId", conversationId.ToString("D"));
            delete.Parameters.AddWithValue("$sequenceNumber", sequenceNumber);
            await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        if (agentHistoryJson is not null)
            await SaveAgentHistoryCoreAsync(connection, transaction, conversationId, agentHistoryJson, cancellationToken).ConfigureAwait(false);

        await TouchConversationAsync(connection, transaction, conversationId, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task RemoveMessagesAfterAsync(Guid conversationId, long sequenceNumber, string? agentHistoryJson = null, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);

        await using (SqliteCommand delete = connection.CreateCommand())
        {
            delete.Transaction = transaction;
            delete.CommandText = "DELETE FROM StoredChatMessages WHERE ConversationId = $conversationId AND SequenceNumber > $sequenceNumber;";
            delete.Parameters.AddWithValue("$conversationId", conversationId.ToString("D"));
            delete.Parameters.AddWithValue("$sequenceNumber", sequenceNumber);
            await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        if (agentHistoryJson is not null)
            await SaveAgentHistoryCoreAsync(connection, transaction, conversationId, agentHistoryJson, cancellationToken).ConfigureAwait(false);

        await TouchConversationAsync(connection, transaction, conversationId, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task TouchConversationAsync(SqliteConnection connection, SqliteTransaction transaction, Guid conversationId, CancellationToken cancellationToken)
    {
        await using SqliteCommand touch = connection.CreateCommand();
        touch.Transaction = transaction;
        touch.CommandText = "UPDATE Conversations SET UpdatedAtUtc = $updated WHERE Id = $id;";
        touch.Parameters.AddWithValue("$updated", FormatTimestamp(DateTimeOffset.UtcNow));
        touch.Parameters.AddWithValue("$id", conversationId.ToString("D"));
        if (await touch.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 0)
            throw new KeyNotFoundException($"Conversation '{conversationId}' was not found.");
    }

    private static async Task SaveAgentHistoryCoreAsync(SqliteConnection connection, SqliteTransaction transaction, Guid conversationId, string historyJson, CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO AgentHistories (ConversationId, HistoryJson, UpdatedAtUtc)
            SELECT c.Id, $json, $updated FROM Conversations c WHERE c.Id = $id
            ON CONFLICT(ConversationId) DO UPDATE SET HistoryJson = excluded.HistoryJson, UpdatedAtUtc = excluded.UpdatedAtUtc;
            """;
        command.Parameters.AddWithValue("$id", conversationId.ToString("D"));
        command.Parameters.AddWithValue("$json", historyJson);
        command.Parameters.AddWithValue("$updated", FormatTimestamp(DateTimeOffset.UtcNow));
        if (await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 0)
            throw new KeyNotFoundException($"Conversation '{conversationId}' was not found.");
    }

    public async Task<bool> DeleteConversationAsync(Guid conversationId, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = connection.BeginTransaction(deferred: false);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "DELETE FROM Conversations WHERE Id = $id;";
        command.Parameters.AddWithValue("$id", conversationId.ToString("D"));
        bool deleted = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) > 0;
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return deleted;
    }

    public async Task<string?> GetAgentHistoryJsonAsync(Guid conversationId, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT HistoryJson FROM AgentHistories WHERE ConversationId = $id;";
        command.Parameters.AddWithValue("$id", conversationId.ToString("D"));
        object? value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return value is null or DBNull ? null : (string)value;
    }

    public async Task SaveAgentHistoryJsonAsync(Guid conversationId, string historyJson, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(historyJson);
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO AgentHistories (ConversationId, HistoryJson, UpdatedAtUtc)
            SELECT c.Id, $json, $updated FROM Conversations c WHERE c.Id = $id
            ON CONFLICT(ConversationId) DO UPDATE SET HistoryJson = excluded.HistoryJson, UpdatedAtUtc = excluded.UpdatedAtUtc;
            """;
        command.Parameters.AddWithValue("$id", conversationId.ToString("D"));
        command.Parameters.AddWithValue("$json", historyJson);
        command.Parameters.AddWithValue("$updated", FormatTimestamp(DateTimeOffset.UtcNow));
        if (await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 0)
            throw new KeyNotFoundException($"Conversation '{conversationId}' was not found.");
    }

    private async Task EnsureInitializedAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _initialized)) return;

        await InitializationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _initialized)) return;

            string? directory = Path.GetDirectoryName(_databasePath);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using (var pragma = connection.CreateCommand())
            {
                // journal_mode cannot be changed inside a transaction.
                pragma.CommandText = "PRAGMA journal_mode=WAL;";
                await pragma.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            }

            await using var transaction = connection.BeginTransaction(deferred: false);
            int existingVersion;
            await using (var readVersion = connection.CreateCommand())
            {
                readVersion.Transaction = transaction;
                readVersion.CommandText = "PRAGMA user_version;";
                existingVersion = Convert.ToInt32(await readVersion.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture);
                if (existingVersion > SchemaVersion)
                    throw new InvalidOperationException($"Database schema version {existingVersion} is newer than supported version {SchemaVersion}.");
                if (existingVersion < 0)
                    throw new InvalidOperationException($"Database schema version {existingVersion} is invalid.");
            }
            await using (var schema = connection.CreateCommand())
            {
                schema.Transaction = transaction;
                schema.CommandText = """
                    CREATE TABLE IF NOT EXISTS Conversations (
                        Id TEXT NOT NULL PRIMARY KEY, Title TEXT NOT NULL, CreatedAtUtc TEXT NOT NULL, UpdatedAtUtc TEXT NOT NULL);
                    CREATE TABLE IF NOT EXISTS StoredChatMessages (
                        Id TEXT NOT NULL PRIMARY KEY,
                        ConversationId TEXT NOT NULL,
                        SequenceNumber INTEGER NOT NULL,
                        Role TEXT NOT NULL CHECK (Role IN ('System', 'User', 'Assistant')),
                        Content TEXT NOT NULL,
                        CreatedAtUtc TEXT NOT NULL,
                        GenerationStatus TEXT NULL CHECK (GenerationStatus IS NULL OR GenerationStatus IN ('Complete', 'Cancelled', 'LimitReached', 'Failed')),
                        UNIQUE (ConversationId, SequenceNumber),
                        FOREIGN KEY (ConversationId) REFERENCES Conversations(Id) ON DELETE CASCADE,
                        CHECK ((Role = 'Assistant' AND GenerationStatus IS NOT NULL) OR (Role <> 'Assistant' AND GenerationStatus IS NULL)));
                    CREATE INDEX IF NOT EXISTS IX_StoredChatMessages_Conversation_Order ON StoredChatMessages (ConversationId, SequenceNumber);
                    CREATE TABLE IF NOT EXISTS ChatMessageAttachments (
                        Id TEXT NOT NULL PRIMARY KEY,
                        MessageId TEXT NOT NULL,
                        Kind TEXT NOT NULL,
                        FilePath TEXT NOT NULL,
                        Prompt TEXT NOT NULL,
                        NegativePrompt TEXT NOT NULL,
                        Width INTEGER NOT NULL,
                        Height INTEGER NOT NULL,
                        Steps INTEGER NOT NULL,
                        CfgScale REAL NOT NULL,
                        Seed INTEGER NOT NULL,
                        CreatedAtUtc TEXT NOT NULL,
                        FOREIGN KEY (MessageId) REFERENCES StoredChatMessages(Id) ON DELETE CASCADE);
                    CREATE INDEX IF NOT EXISTS IX_ChatMessageAttachments_Message ON ChatMessageAttachments (MessageId);
                    CREATE TABLE IF NOT EXISTS AgentHistories (
                        ConversationId TEXT NOT NULL PRIMARY KEY,
                        HistoryJson TEXT NOT NULL,
                        UpdatedAtUtc TEXT NOT NULL,
                        FOREIGN KEY (ConversationId) REFERENCES Conversations(Id) ON DELETE CASCADE);
                    """;
                await schema.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
            if (existingVersion < SchemaVersion)
            {
                await using var setVersion = connection.CreateCommand();
                setVersion.Transaction = transaction;
                setVersion.CommandText = $"PRAGMA user_version = {SchemaVersion};";
                await setVersion.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            Volatile.Write(ref _initialized, true);
        }
        finally { InitializationGate.Release(); }
    }

    private async Task<SqliteConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        return connection;
    }

    private static void ValidateMessageMetadata(ChatRole role, AssistantGenerationStatus? status)
    {
        if (!Enum.IsDefined(role)) throw new ArgumentOutOfRangeException(nameof(role));
        if (role == ChatRole.Assistant && status is null) throw new ArgumentException("Assistant messages require a generation status.", nameof(status));
        if (role != ChatRole.Assistant && status is not null) throw new ArgumentException("Only assistant messages may have a generation status.", nameof(status));
        if (status is { } value && !Enum.IsDefined(value)) throw new ArgumentOutOfRangeException(nameof(status));
    }

    private static Conversation ReadConversation(SqliteDataReader reader) => new(Guid.Parse(reader.GetString(0)), reader.GetString(1), ParseTimestamp(reader.GetString(2)), ParseTimestamp(reader.GetString(3)));
    private static StoredChatMessage ReadMessage(SqliteDataReader reader) => new(Guid.Parse(reader.GetString(0)), Guid.Parse(reader.GetString(1)), reader.GetInt64(2), ParseRole(reader.GetString(3)), reader.GetString(4), ParseTimestamp(reader.GetString(5)), reader.IsDBNull(6) ? null : ParseStatus(reader.GetString(6)));
    private static ChatRole ParseRole(string value) => ParseEnum<ChatRole>(value, "chat role");
    private static AssistantGenerationStatus ParseStatus(string value) => ParseEnum<AssistantGenerationStatus>(value, "generation status");
    private static TEnum ParseEnum<TEnum>(string value, string description) where TEnum : struct, Enum =>
        Enum.TryParse(value, ignoreCase: false, out TEnum parsed) && Enum.IsDefined(parsed) &&
        string.Equals(Enum.GetName(parsed), value, StringComparison.Ordinal)
            ? parsed
            : throw new InvalidDataException($"Unknown {description} '{value}'.");
    private static string FormatTimestamp(DateTimeOffset value) => value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
    private static DateTimeOffset ParseTimestamp(string value) => DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
}
