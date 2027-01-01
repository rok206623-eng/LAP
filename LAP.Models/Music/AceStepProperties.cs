using System.Text.Json;

namespace LAP.Models.Music;

/// <summary>
/// Ответ GET /props: реестр моделей каталога --models. Пути не нужны:
/// /synth принимает имена GGUF-файлов (например, acestep-v15-turbo-Q4_K_M.gguf).
/// </summary>
public sealed record AceStepProperties(
    IReadOnlyList<string> DitModels,
    IReadOnlyList<string> LmModels,
    IReadOnlyList<string> EmbeddingModels,
    IReadOnlyList<string> VaeModels,
    IReadOnlyList<string> Adapters,
    string? DefaultOutputFormat,
    int MaxBatch)
{
    public bool HasDitModels => DitModels.Count > 0;

    /// <summary>Есть ли полный набор моделей для пайплайна text2music.</summary>
    public bool HasMusicPipeline => DitModels.Count > 0 && VaeModels.Count > 0;

    public static AceStepProperties? TryParse(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;

        try
        {
            using JsonDocument document = JsonDocument.Parse(json);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("models", out JsonElement models) ||
                models.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            string? defaultFormat = null;
            int maxBatch = 0;
            if (root.TryGetProperty("default", out JsonElement defaults) &&
                defaults.ValueKind == JsonValueKind.Object &&
                defaults.TryGetProperty("output_format", out JsonElement format) &&
                format.ValueKind == JsonValueKind.String)
            {
                defaultFormat = format.GetString();
            }

            if (root.TryGetProperty("cli", out JsonElement cli) &&
                cli.ValueKind == JsonValueKind.Object &&
                cli.TryGetProperty("max_batch", out JsonElement maxBatchElement) &&
                maxBatchElement.ValueKind == JsonValueKind.Number &&
                maxBatchElement.TryGetInt32(out int declaredMaxBatch))
            {
                maxBatch = declaredMaxBatch;
            }

            return new AceStepProperties(
                ReadNames(models, "dit"),
                ReadNames(models, "lm"),
                ReadNames(models, "embedding"),
                ReadNames(models, "vae"),
                ReadNames(root, "adapters"),
                defaultFormat,
                maxBatch);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static IReadOnlyList<string> ReadNames(JsonElement element, string propertyName)
    {
        var names = new List<string>();
        if (!element.TryGetProperty(propertyName, out JsonElement value) ||
            value.ValueKind != JsonValueKind.Array)
        {
            return names;
        }

        foreach (JsonElement item in value.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } name)
                names.Add(name);
        }

        return names;
    }
}
