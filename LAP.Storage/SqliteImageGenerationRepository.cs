using System.Globalization;
using LAP.Core.Images;
using Microsoft.Data.Sqlite;

namespace LAP.Storage;

public sealed class SqliteImageGenerationRepository : IImageGenerationRepository
{
    private const int SchemaVersion = 1;
    private static readonly SemaphoreSlim InitializationGate = new(1, 1);
    private readonly string _databasePath;
    private readonly string _connectionString;
    private bool _initialized;

    public SqliteImageGenerationRepository(string? databasePath = null)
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
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LAP", "image-history.db");

    private static string FormatTimestamp(DateTimeOffset timestamp) =>
        timestamp.ToString("yyyy-MM-ddTHH:mm:ss.fffffffzzz", CultureInfo.InvariantCulture);

    private static DateTimeOffset ParseTimestamp(string text) =>
        DateTimeOffset.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    private static string PathsToJson(IReadOnlyList<string> paths) =>
        System.Text.Json.JsonSerializer.Serialize(paths);

    private static IReadOnlyList<string> PathsFromJson(string json) =>
        System.Text.Json.JsonSerializer.Deserialize<List<string>>(json) ?? [];

    public async Task<ImageGenerationRecord> AddAsync(ImageGenerationRecord record, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = connection.BeginTransaction(deferred: false);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO ImageGenerations (Id, CreatedAtUtc, ModelPath, Prompt, NegativePrompt, Width, Height, Steps, CfgScale, Seed, Count, ExecutablePath, OutputDirectory, ResultPaths, Success, ErrorMessage)
            VALUES ($id, $created, $model, $prompt, $negPrompt, $width, $height, $steps, $cfg, $seed, $count, $exe, $outDir, $paths, $success, $error);
            """;
        command.Parameters.AddWithValue("$id", record.Id.ToString("D"));
        command.Parameters.AddWithValue("$created", FormatTimestamp(record.CreatedAtUtc));
        command.Parameters.AddWithValue("$model", record.ModelPath);
        command.Parameters.AddWithValue("$prompt", record.Prompt);
        command.Parameters.AddWithValue("$negPrompt", record.NegativePrompt);
        command.Parameters.AddWithValue("$width", record.Width);
        command.Parameters.AddWithValue("$height", record.Height);
        command.Parameters.AddWithValue("$steps", record.Steps);
        command.Parameters.AddWithValue("$cfg", record.CfgScale);
        command.Parameters.AddWithValue("$seed", record.Seed);
        command.Parameters.AddWithValue("$count", record.Count);
        command.Parameters.AddWithValue("$exe", record.ExecutablePath);
        command.Parameters.AddWithValue("$outDir", record.OutputDirectory);
        command.Parameters.AddWithValue("$paths", PathsToJson(record.ResultPaths));
        command.Parameters.AddWithValue("$success", record.Success ? 1 : 0);
        command.Parameters.AddWithValue("$error", record.ErrorMessage ?? (object)DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return record;
    }

    public async Task<IReadOnlyList<ImageGenerationRecord>> GetRecentAsync(int limit = 50, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id, CreatedAtUtc, ModelPath, Prompt, NegativePrompt, Width, Height, Steps, CfgScale, Seed, Count, ExecutablePath, OutputDirectory, ResultPaths, Success, ErrorMessage
            FROM ImageGenerations ORDER BY CreatedAtUtc DESC LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$limit", limit);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var result = new List<ImageGenerationRecord>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            result.Add(new ImageGenerationRecord(
                Guid.Parse(reader.GetString(0)),
                ParseTimestamp(reader.GetString(1)),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.GetInt32(5),
                reader.GetInt32(6),
                reader.GetInt32(7),
                reader.GetDouble(8),
                reader.GetInt64(9),
                reader.GetInt32(10),
                reader.GetString(11),
                reader.GetString(12),
                PathsFromJson(reader.GetString(13)),
                reader.GetBoolean(14),
                reader.IsDBNull(15) ? null : reader.GetString(15)));
        }
        return result;
    }

    public async Task<ImageGenerationRecord?> GetAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id, CreatedAtUtc, ModelPath, Prompt, NegativePrompt, Width, Height, Steps, CfgScale, Seed, Count, ExecutablePath, OutputDirectory, ResultPaths, Success, ErrorMessage
            FROM ImageGenerations WHERE Id = $id;
            """;
        command.Parameters.AddWithValue("$id", id.ToString("D"));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            return null;
        return new ImageGenerationRecord(
            Guid.Parse(reader.GetString(0)),
            ParseTimestamp(reader.GetString(1)),
            reader.GetString(2),
            reader.GetString(3),
            reader.GetString(4),
            reader.GetInt32(5),
            reader.GetInt32(6),
            reader.GetInt32(7),
            reader.GetDouble(8),
            reader.GetInt64(9),
            reader.GetInt32(10),
            reader.GetString(11),
            reader.GetString(12),
            PathsFromJson(reader.GetString(13)),
            reader.GetBoolean(14),
            reader.IsDBNull(15) ? null : reader.GetString(15));
    }

    public async Task<bool> DeleteAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = connection.BeginTransaction(deferred: false);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "DELETE FROM ImageGenerations WHERE Id = $id;";
        command.Parameters.AddWithValue("$id", id.ToString("D"));
        bool deleted = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) > 0;
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return deleted;
    }

    private async Task EnsureInitializedAsync(CancellationToken cancellationToken)
    {
        if (_initialized) return;
        await InitializationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_initialized) return;
            await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE IF NOT EXISTS ImageGenerations (
                    Id TEXT PRIMARY KEY NOT NULL,
                    CreatedAtUtc TEXT NOT NULL,
                    ModelPath TEXT NOT NULL,
                    Prompt TEXT NOT NULL,
                    NegativePrompt TEXT NOT NULL,
                    Width INTEGER NOT NULL,
                    Height INTEGER NOT NULL,
                    Steps INTEGER NOT NULL,
                    CfgScale REAL NOT NULL,
                    Seed INTEGER NOT NULL,
                    Count INTEGER NOT NULL,
                    ExecutablePath TEXT NOT NULL,
                    OutputDirectory TEXT NOT NULL,
                    ResultPaths TEXT NOT NULL,
                    Success INTEGER NOT NULL,
                    ErrorMessage TEXT
                );
                CREATE INDEX IF NOT EXISTS IX_ImageGenerations_CreatedAtUtc ON ImageGenerations(CreatedAtUtc DESC);
                """;
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            _initialized = true;
        }
        finally
        {
            InitializationGate.Release();
        }
    }

    private async Task<SqliteConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        return connection;
    }
}