using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using LAP.Agent;
using LAP.Core.Conversations;

namespace LAP.APP.Services;

/// <summary>Результат вызова инструмента генерации музыки.</summary>
public sealed record MusicGenerationToolExecutionResult(
    bool Success,
    bool Cancelled,
    string Content,
    string? ErrorMessage,
    string? FilePath);

/// <summary>
/// Инструмент Agent: генерация музыки через ace-server (acestep.cpp).
/// Возвращает модели только путь к файлу и метаданные, без Base64.
/// </summary>
public sealed class MusicGenerationTool : IAgentTool
{
    public const string ToolName = "generate_music";

    /// <summary>Тип вложения в истории чата для сгенерированной музыки.</summary>
    public const string AttachmentKind = "music";

    private const string ParametersSchema = """
        {
          "type": "object",
          "properties": {
            "caption": {
              "type": "string",
              "description": "Описание музыки: жанр, инструменты, настроение, темп."
            },
            "lyrics": {
              "type": "string",
              "description": "Текст песни со структурой ([verse], [chorus]). Пустое значение — движок сочинит текст сам. Для инструментала оставь пустым и задай instrumental=true."
            },
            "instrumental": {
              "type": "boolean",
              "description": "Инструментальный трек без вокала. По умолчанию false."
            },
            "duration_seconds": {
              "type": "number",
              "minimum": 5,
              "maximum": 600,
              "description": "Длительность в секундах (5–600). 0 — автоматически по структуре трека."
            },
            "model": {
              "type": "string",
              "description": "Имя GGUF-файла DiT-модели из каталога ACE-Step (например, acestep-v15-turbo-Q4_K_M.gguf). Пусто — первая доступная."
            },
            "output_format": {
              "type": "string",
              "enum": ["mp3", "wav"],
              "description": "Формат файла: mp3 (по умолчанию) или wav."
            },
            "seed": {
              "type": "integer",
              "description": "Seed генерации; -1 означает случайный seed. По умолчанию -1."
            }
          },
          "required": ["caption"],
          "additionalProperties": false
        }
        """;

    private static readonly JsonSerializerOptions ResultJsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly MusicGenerationService _service;

    public MusicGenerationTool(MusicGenerationService service)
    {
        _service = service ?? throw new ArgumentNullException(nameof(service));
        Definition = new AgentToolDefinition(
            ToolName,
            "Генерирует музыку на локальном ace-server (acestep.cpp) и сохраняет файл в каталог " +
            "музыки LAP. Поддерживает инструментал, текст песни (lyrics), длительность и выбор " +
            "DiT-модели. Возвращает JSON с путём к аудиофайлу, форматом и длительностью. " +
            "Base64 в ответ не включается.",
            ParametersSchema);
    }

    public AgentToolDefinition Definition { get; }

    public async Task<string> ExecuteAsync(
        JsonElement arguments,
        CancellationToken cancellationToken = default)
    {
        MusicGenerationToolExecutionResult result =
            await ExecuteWithResultAsync(arguments, cancellationToken).ConfigureAwait(false);
        return result.Content;
    }

    public async Task<MusicGenerationToolExecutionResult> ExecuteWithResultAsync(
        JsonElement arguments,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        MusicGenerationServiceRequest request = ParseRequest(arguments);

        MusicGenerationServiceResult result = await _service
            .GenerateAsync(request, cancellationToken)
            .ConfigureAwait(false);

        if (result.Cancelled && cancellationToken.IsCancellationRequested)
            cancellationToken.ThrowIfCancellationRequested();

        string? error = result.Success
            ? null
            : result.ErrorMessage ??
              (result.Cancelled ? "Генерация музыки отменена." : "Не удалось сгенерировать музыку.");

        var payload = new
        {
            success = result.Success,
            cancelled = result.Cancelled,
            music_path = result.FilePath,
            format = result.Format,
            model = result.Model,
            duration_seconds = result.DurationSeconds,
            job_id = result.JobId,
            warning = result.WarningMessage,
            error
        };

        return new MusicGenerationToolExecutionResult(
            result.Success,
            result.Cancelled,
            JsonSerializer.Serialize(payload, ResultJsonOptions),
            error,
            result.FilePath);
    }

    /// <summary>Извлекает вложение-аудио из JSON-результата инструмента.</summary>
    public static bool TryReadAttachment(string content, out ChatMessageAttachmentDraft attachment)
    {
        attachment = null!;
        if (string.IsNullOrWhiteSpace(content))
            return false;

        try
        {
            using JsonDocument document = JsonDocument.Parse(content);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("success", out JsonElement success) ||
                success.ValueKind != JsonValueKind.True ||
                !root.TryGetProperty("music_path", out JsonElement pathElement) ||
                pathElement.ValueKind != JsonValueKind.String ||
                pathElement.GetString() is not { Length: > 0 } path)
            {
                return false;
            }

            attachment = new ChatMessageAttachmentDraft(
                AttachmentKind,
                path,
                ReadString(root, "model") ?? string.Empty,
                string.Empty,
                0,
                0,
                0,
                0,
                -1);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static MusicGenerationServiceRequest ParseRequest(JsonElement arguments)
    {
        if (arguments.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("Аргументы generate_music должны быть JSON-объектом.");

        string caption = ReadString(arguments, "caption")?.Trim() ?? string.Empty;
        string lyrics = ReadString(arguments, "lyrics")?.Trim() ?? string.Empty;
        string model = ReadString(arguments, "model")?.Trim() ?? string.Empty;
        string format = ReadString(arguments, "output_format")?.Trim() ?? "mp3";
        bool instrumental = ReadBool(arguments, "instrumental") ?? false;
        double duration = ReadDouble(arguments, "duration_seconds") ?? 0;
        long seed = ReadLong(arguments, "seed") ?? -1;

        return new MusicGenerationServiceRequest(
            caption,
            lyrics,
            instrumental,
            duration,
            model,
            format,
            seed);
    }

    private static string? ReadString(JsonElement source, string propertyName)
    {
        if (source.ValueKind != JsonValueKind.Object ||
            !source.TryGetProperty(propertyName, out JsonElement element))
        {
            return null;
        }

        return element.ValueKind == JsonValueKind.String ? element.GetString() : null;
    }

    private static bool? ReadBool(JsonElement source, string propertyName)
    {
        if (source.ValueKind != JsonValueKind.Object ||
            !source.TryGetProperty(propertyName, out JsonElement element))
        {
            return null;
        }

        return element.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => null
        };
    }

    private static double? ReadDouble(JsonElement source, string propertyName)
    {
        if (source.ValueKind != JsonValueKind.Object ||
            !source.TryGetProperty(propertyName, out JsonElement element))
        {
            return null;
        }

        return element.ValueKind == JsonValueKind.Number && element.TryGetDouble(out double value)
            ? value
            : null;
    }

    private static long? ReadLong(JsonElement source, string propertyName)
    {
        if (source.ValueKind != JsonValueKind.Object ||
            !source.TryGetProperty(propertyName, out JsonElement element))
        {
            return null;
        }

        return element.ValueKind == JsonValueKind.Number && element.TryGetInt64(out long value)
            ? value
            : null;
    }
}
