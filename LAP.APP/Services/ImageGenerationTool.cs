using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using LAP.Agent;
using LAP.Core.Conversations;

namespace LAP.APP.Services;

/// <summary>Результат вызова инструмента генерации изображения.</summary>
public sealed record ImageGenerationToolExecutionResult(
    bool Success,
    bool Cancelled,
    string Content,
    string? ErrorMessage,
    ImageGenerationParameters Parameters,
    IReadOnlyList<string> ImagePaths);

/// <summary>
/// Общий инструмент генерации изображений для LAP Agent и основной чат-модели.
/// Возвращает модели только путь к файлу и метаданные, без Base64.
/// </summary>
public sealed class ImageGenerationTool : IAgentTool
{
    public const string ToolName = "generate_image";

    private const string ParametersSchema = """
        {
          "type": "object",
          "properties": {
            "prompt": {
              "type": "string",
              "description": "Текстовое описание изображения для генерации."
            },
            "negative_prompt": {
              "type": "string",
              "description": "Необязательное описание того, что не должно быть на изображении."
            },
            "width": {
              "type": "integer",
              "minimum": 64,
              "maximum": 4096,
              "description": "Ширина генерации в пикселях. Всегда указывайте вместе с height. Для высокого разрешения это целевая ширина, делённая на 4 (2K 2560x1440 → 640x360). По умолчанию 512."
            },
            "height": {
              "type": "integer",
              "minimum": 64,
              "maximum": 4096,
              "description": "Высота генерации в пикселях. Всегда указывайте вместе с width и с пропорциями целевого изображения. По умолчанию 512."
            },
            "steps": {
              "type": "integer",
              "minimum": 1,
              "maximum": 200,
              "description": "Число шагов генерации. По умолчанию 20."
            },
            "cfg_scale": {
              "type": "number",
              "minimum": 0,
              "maximum": 50,
              "description": "CFG scale. По умолчанию 7."
            },
            "seed": {
              "type": "integer",
              "description": "Seed генерации; -1 означает случайный seed. По умолчанию -1."
            },
            "count": {
              "type": "integer",
              "minimum": 1,
              "maximum": 32,
              "description": "Количество изображений. По умолчанию 1."
            }
          },
          "required": ["prompt"],
          "additionalProperties": false
        }
        """;

    private static readonly JsonSerializerOptions ResultJsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly ImageGenerationService _service;

    public ImageGenerationTool(ImageGenerationService service)
    {
        _service = service ?? throw new ArgumentNullException(nameof(service));
        Definition = new AgentToolDefinition(
            ToolName,
            "Генерирует изображение на локальном sd-server (stable-diffusion.cpp) и сохраняет файл " +
            "в каталог изображений LAP. Возвращает JSON с путём к изображению и параметрами генерации. " +
            "Base64 в ответ не включается.",
            ParametersSchema);
    }

    public AgentToolDefinition Definition { get; }

    /// <summary>
    /// Размеры, рассчитанные из явного запроса пользователя. Когда план задан,
    /// инструмент не принимает квадратную генерацию вместо запрошенного формата:
    /// при несовпадении пропорций используется размер генерации из плана.
    /// </summary>
    public ImageSizePlan? SizePlan { get; set; }

    public async Task<string> ExecuteAsync(
        JsonElement arguments,
        CancellationToken cancellationToken = default)
    {
        ImageGenerationToolExecutionResult result =
            await ExecuteWithResultAsync(arguments, cancellationToken).ConfigureAwait(false);
        return result.Content;
    }

    public async Task<ImageGenerationToolExecutionResult> ExecuteWithResultAsync(
        JsonElement arguments,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ImageGenerationServiceRequest request = ParseRequest(arguments);

        ImageSizePlan? plan = SizePlan;
        bool planApplied = false;
        if (plan is not null && !HasPlannedAspect(request.Width, request.Height, plan))
        {
            request = new ImageGenerationServiceRequest(
                request.Prompt,
                request.NegativePrompt,
                plan.GenerationWidth,
                plan.GenerationHeight,
                request.Steps,
                request.CfgScale,
                request.Seed,
                request.Count);
            planApplied = true;
        }

        ImageGenerationServiceResult result = await _service
            .GenerateAsync(request, cancellationToken)
            .ConfigureAwait(false);

        if (result.Cancelled && cancellationToken.IsCancellationRequested)
            cancellationToken.ThrowIfCancellationRequested();

        string? error = result.Success
            ? null
            : result.ErrorMessage ??
              (result.Cancelled ? "Генерация изображения отменена." : "Не удалось сгенерировать изображение.");

        string content = BuildResultJson(
            result.Success,
            result.Cancelled,
            result.ImagePaths,
            result.Parameters,
            error,
            result.WarningMessage,
            plan,
            planApplied);

        return new ImageGenerationToolExecutionResult(
            result.Success,
            result.Cancelled,
            content,
            error,
            result.Parameters,
            result.ImagePaths);
    }

    /// <summary>Извлекает вложения изображений из JSON-результата инструмента.</summary>
    public static bool TryReadAttachments(
        string content,
        out IReadOnlyList<ChatMessageAttachmentDraft> attachments)
    {
        attachments = Array.Empty<ChatMessageAttachmentDraft>();
        if (string.IsNullOrWhiteSpace(content))
            return false;

        try
        {
            using JsonDocument document = JsonDocument.Parse(content);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("success", out JsonElement success) ||
                success.ValueKind != JsonValueKind.True)
            {
                return false;
            }

            if (!root.TryGetProperty("image_paths", out JsonElement paths) ||
                paths.ValueKind != JsonValueKind.Array)
            {
                return false;
            }

            string prompt = string.Empty;
            string negativePrompt = string.Empty;
            int width = 0;
            int height = 0;
            int steps = 0;
            double cfgScale = 0;
            long seed = -1;
            if (root.TryGetProperty("parameters", out JsonElement parameters) &&
                parameters.ValueKind == JsonValueKind.Object)
            {
                prompt = ReadString(parameters, "prompt") ?? string.Empty;
                negativePrompt = ReadString(parameters, "negative_prompt") ?? string.Empty;
                width = ReadInt(parameters, "width") ?? 0;
                height = ReadInt(parameters, "height") ?? 0;
                steps = ReadInt(parameters, "steps") ?? 0;
                cfgScale = ReadDouble(parameters, "cfg_scale") ?? 0;
                seed = ReadLong(parameters, "seed") ?? -1;
            }

            var drafts = new List<ChatMessageAttachmentDraft>();
            foreach (JsonElement pathElement in paths.EnumerateArray())
            {
                if (pathElement.ValueKind != JsonValueKind.String)
                    continue;
                string? path = pathElement.GetString();
                if (string.IsNullOrWhiteSpace(path))
                    continue;

                drafts.Add(new ChatMessageAttachmentDraft(
                    "image",
                    path,
                    prompt,
                    negativePrompt,
                    width,
                    height,
                    steps,
                    cfgScale,
                    seed));
            }

            if (drafts.Count == 0)
                return false;

            attachments = drafts;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static ImageGenerationServiceRequest ParseRequest(JsonElement arguments)
    {
        if (arguments.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("Tool arguments must be a JSON object.");

        string prompt = RequiredString(arguments, "prompt").Trim();
        if (prompt.Length == 0)
            throw new ArgumentException("prompt must not be empty.");
        if (prompt.Length > 8_000)
            throw new ArgumentException("prompt is too long (maximum 8000 characters).");

        string negativePrompt = OptionalString(arguments, "negative_prompt") ?? string.Empty;
        if (negativePrompt.Length > 8_000)
            throw new ArgumentException("negative_prompt is too long (maximum 8000 characters).");

        int width = OptionalInt32(arguments, "width") ?? 512;
        int height = OptionalInt32(arguments, "height") ?? 512;
        int steps = OptionalInt32(arguments, "steps") ?? 20;
        double cfgScale = OptionalDouble(arguments, "cfg_scale") ?? 7.0;
        long seed = OptionalInt64(arguments, "seed") ?? -1;
        int count = OptionalInt32(arguments, "count") ?? 1;

        if (width is < 64 or > 4096 || height is < 64 or > 4096)
            throw new ArgumentException("width and height must be between 64 and 4096.");
        if (steps is < 1 or > 200)
            throw new ArgumentException("steps must be between 1 and 200.");
        if (double.IsNaN(cfgScale) || double.IsInfinity(cfgScale) || cfgScale is < 0 or > 50)
            throw new ArgumentException("cfg_scale must be between 0 and 50.");
        if (seed < -1)
            throw new ArgumentException("seed must be -1 (random) or a non-negative integer.");
        if (count is < 1 or > 32)
            throw new ArgumentException("count must be between 1 and 32.");

        return new ImageGenerationServiceRequest(
            prompt,
            negativePrompt,
            width,
            height,
            steps,
            cfgScale,
            seed,
            count);
    }

    /// <summary>Совпадают ли пропорции аргументов модели с планом размеров.</summary>
    private static bool HasPlannedAspect(int width, int height, ImageSizePlan plan)
    {
        if (width <= 0 || height <= 0)
            return false;

        double actual = (double)width / height;
        double planned = (double)plan.GenerationWidth / plan.GenerationHeight;
        return Math.Abs(actual - planned) <= planned * 0.01;
    }

    private static string BuildResultJson(
        bool success,
        bool cancelled,
        IReadOnlyList<string> imagePaths,
        ImageGenerationParameters parameters,
        string? error,
        string? warning,
        ImageSizePlan? plan,
        bool planApplied)
    {
        var result = new
        {
            success,
            cancelled,
            image_path = imagePaths.Count > 0 ? imagePaths[0] : null,
            image_paths = imagePaths,
            parameters = new
            {
                prompt = parameters.Prompt,
                negative_prompt = parameters.NegativePrompt,
                width = parameters.Width,
                height = parameters.Height,
                steps = parameters.Steps,
                cfg_scale = parameters.CfgScale,
                seed = parameters.Seed,
                count = parameters.Count
            },
            size_plan = plan is null
                ? null
                : new
                {
                    target_width = plan.TargetWidth,
                    target_height = plan.TargetHeight,
                    generation_width = plan.GenerationWidth,
                    generation_height = plan.GenerationHeight,
                    applied = planApplied
                },
            warning,
            error
        };

        return JsonSerializer.Serialize(result, ResultJsonOptions);
    }

    private static string RequiredString(JsonElement obj, string propertyName)
    {
        if (!obj.TryGetProperty(propertyName, out JsonElement element) ||
            element.ValueKind != JsonValueKind.String)
        {
            throw new ArgumentException($"'{propertyName}' must be a string.");
        }

        return element.GetString() ?? string.Empty;
    }

    private static string? OptionalString(JsonElement obj, string propertyName)
    {
        if (!obj.TryGetProperty(propertyName, out JsonElement element) ||
            element.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (element.ValueKind != JsonValueKind.String)
            throw new ArgumentException($"'{propertyName}' must be a string.");

        return element.GetString();
    }

    private static int? OptionalInt32(JsonElement obj, string propertyName)
    {
        if (!obj.TryGetProperty(propertyName, out JsonElement element) ||
            element.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out int value))
            return value;

        throw new ArgumentException($"'{propertyName}' must be an integer.");
    }

    private static long? OptionalInt64(JsonElement obj, string propertyName)
    {
        if (!obj.TryGetProperty(propertyName, out JsonElement element) ||
            element.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (element.ValueKind == JsonValueKind.Number && element.TryGetInt64(out long value))
            return value;

        throw new ArgumentException($"'{propertyName}' must be an integer.");
    }

    private static double? OptionalDouble(JsonElement obj, string propertyName)
    {
        if (!obj.TryGetProperty(propertyName, out JsonElement element) ||
            element.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (element.ValueKind == JsonValueKind.Number && element.TryGetDouble(out double value))
            return value;

        throw new ArgumentException($"'{propertyName}' must be a number.");
    }

    private static string? ReadString(JsonElement obj, string propertyName) =>
        obj.TryGetProperty(propertyName, out JsonElement element) &&
        element.ValueKind == JsonValueKind.String
            ? element.GetString()
            : null;

    private static int? ReadInt(JsonElement obj, string propertyName) =>
        obj.TryGetProperty(propertyName, out JsonElement element) &&
        element.ValueKind == JsonValueKind.Number &&
        element.TryGetInt32(out int value)
            ? value
            : null;

    private static long? ReadLong(JsonElement obj, string propertyName) =>
        obj.TryGetProperty(propertyName, out JsonElement element) &&
        element.ValueKind == JsonValueKind.Number &&
        element.TryGetInt64(out long value)
            ? value
            : null;

    private static double? ReadDouble(JsonElement obj, string propertyName) =>
        obj.TryGetProperty(propertyName, out JsonElement element) &&
        element.ValueKind == JsonValueKind.Number &&
        element.TryGetDouble(out double value)
            ? value
            : null;
}
