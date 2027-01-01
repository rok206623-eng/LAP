using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using LAP.Agent;

namespace LAP.APP.Services;

/// <summary>
/// Инструмент Agent для увеличения (upscale) изображения через локальный ESRGAN
/// stable-diffusion.cpp. Оригинал не изменяется, результат сохраняется в каталог
/// изображений LAP. Возвращает модели JSON с путём к файлу и метаданными.
/// Поддерживает фиксированное число проходов (repeats) и целевое разрешение
/// (target_width/target_height) с автоматическим выбором проходов и финальным
/// изменением размера без искажения пропорций.
/// </summary>
public sealed class UpscaleImageTool : IAgentTool
{
    public const string ToolName = "upscale_image";

    private const string ParametersSchema = """
        {
          "type": "object",
          "properties": {
            "image_path": {
              "type": "string",
              "description": "Путь к исходному изображению (PNG, JPEG, WebP или BMP), например путь из результата generate_image."
            },
            "repeats": {
              "type": "integer",
              "minimum": 1,
              "maximum": 4,
              "description": "Фиксированное число проходов ESRGAN (1 = однократное увеличение модели, обычно 4x; 2 = 16x). Не указывайте вместе с target_width/target_height."
            },
            "target_width": {
              "type": "integer",
              "minimum": 64,
              "maximum": 16384,
              "description": "Целевая ширина результата в пикселях, например 2560 для 2K или 3840 для 4K. Указывается вместе с target_height; число проходов ESRGAN выбирается автоматически."
            },
            "target_height": {
              "type": "integer",
              "minimum": 64,
              "maximum": 16384,
              "description": "Целевая высота результата в пикселях, например 1440 для 2K или 2160 для 4K. Указывается вместе с target_width."
            },
            "tile_size": {
              "type": "integer",
              "minimum": 32,
              "maximum": 2048,
              "description": "Размер тайла ESRGAN в пикселях. По умолчанию 128."
            }
          },
          "required": ["image_path"],
          "additionalProperties": false
        }
        """;

    private static readonly JsonSerializerOptions ResultJsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly ImageUpscaleService _service;

    public UpscaleImageTool(ImageUpscaleService service)
    {
        _service = service ?? throw new ArgumentNullException(nameof(service));
        Definition = new AgentToolDefinition(
            ToolName,
            "Увеличивает существующее изображение локальным ESRGAN (stable-diffusion.cpp) и сохраняет " +
            "результат в каталог изображений LAP отдельным файлом, не перезаписывая оригинал. Возвращает JSON " +
            "с путём к готовому файлу, размерами и параметрами upscale. Base64 в ответ не включается. " +
            "Для фиксированного увеличения 2x/4x используйте repeats (1..4). Для высокого разрешения (2K, 4K) " +
            "передайте путь из generate_image и целевое разрешение target_width/target_height: число проходов " +
            "ESRGAN будет выбрано автоматически, а итоговый файл будет точно target_width×target_height; " +
            "фактические размеры возвращаются в parameters.output_width/output_height.",
            ParametersSchema);
    }

    public AgentToolDefinition Definition { get; }

    /// <summary>
    /// Размеры, рассчитанные из явного запроса пользователя. Когда план задан,
    /// итоговый файл всегда доводится до целевого разрешения плана, даже если
    /// модель передала другие (например квадратные) target_width/target_height.
    /// </summary>
    public ImageSizePlan? SizePlan { get; set; }

    public async Task<string> ExecuteAsync(
        JsonElement arguments,
        CancellationToken cancellationToken = default)
    {
        ImageUpscaleServiceRequest request = ParseRequest(arguments);

        ImageSizePlan? plan = SizePlan;
        bool planApplied = false;
        if (plan is not null &&
            (request.TargetWidth != plan.TargetWidth || request.TargetHeight != plan.TargetHeight))
        {
            request = new ImageUpscaleServiceRequest(
                request.ImagePath,
                null,
                request.TileSize,
                plan.TargetWidth,
                plan.TargetHeight);
            planApplied = true;
        }

        ImageUpscaleServiceResult result = await _service
            .UpscaleAsync(request, cancellationToken)
            .ConfigureAwait(false);

        if (result.Cancelled && cancellationToken.IsCancellationRequested)
            cancellationToken.ThrowIfCancellationRequested();

        string? error = result.Success
            ? null
            : result.ErrorMessage ??
              (result.Cancelled ? "Upscale изображения отменён." : "Не удалось выполнить upscale изображения.");

        var payload = new
        {
            success = result.Success,
            cancelled = result.Cancelled,
            image_path = result.OutputPath,
            source_path = result.Parameters?.SourcePath ?? request.ImagePath,
            parameters = result.Parameters is null
                ? null
                : new
                {
                    repeats = result.Parameters.Repeats,
                    tile_size = result.Parameters.TileSize,
                    scale = result.Parameters.Scale,
                    upscale_model = result.Parameters.UpscaleModelPath,
                    source_width = result.Parameters.SourceWidth,
                    source_height = result.Parameters.SourceHeight,
                    target_width = result.Parameters.TargetWidth,
                    target_height = result.Parameters.TargetHeight,
                    output_width = result.Parameters.OutputWidth,
                    output_height = result.Parameters.OutputHeight,
                    resize_performed = result.Parameters.ResizePerformed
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
            error
        };

        return JsonSerializer.Serialize(payload, ResultJsonOptions);
    }

    private static ImageUpscaleServiceRequest ParseRequest(JsonElement arguments)
    {
        if (arguments.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("Tool arguments must be a JSON object.");

        string imagePath = RequiredString(arguments, "image_path").Trim();
        if (imagePath.Length == 0)
            throw new ArgumentException("image_path must not be empty.");
        if (imagePath.Length > 4_096)
            throw new ArgumentException("image_path is too long (maximum 4096 characters).");

        int? repeats = OptionalInt32(arguments, "repeats");
        int tileSize = OptionalInt32(arguments, "tile_size") ?? 128;
        int? targetWidth = OptionalInt32(arguments, "target_width");
        int? targetHeight = OptionalInt32(arguments, "target_height");

        if (tileSize is < 32 or > 2048)
            throw new ArgumentException("tile_size must be between 32 and 2048.");

        bool hasTarget = targetWidth.HasValue || targetHeight.HasValue;
        if (hasTarget)
        {
            if (targetWidth is null || targetHeight is null)
                throw new ArgumentException("target_width and target_height must be specified together.");
            if (targetWidth is < 64 or > 16384 || targetHeight is < 64 or > 16384)
                throw new ArgumentException("target_width and target_height must be between 64 and 16384.");
            if (repeats.HasValue)
                throw new ArgumentException("Specify either repeats or target_width/target_height, not both.");
        }
        else if (repeats.HasValue && repeats is < 1 or > 4)
        {
            throw new ArgumentException("repeats must be between 1 and 4.");
        }

        return new ImageUpscaleServiceRequest(
            imagePath,
            hasTarget ? null : repeats ?? 1,
            tileSize,
            targetWidth,
            targetHeight);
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
}
