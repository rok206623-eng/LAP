using System.Text.Json;
using LAP.Agent;
using LAP.Core.Conversations;

namespace LAP.APP.Services;

/// <summary>
/// Извлекает вложения-изображения из результатов инструментов Agent
/// (generate_image и upscale_image). Возвращает только пути к файлам и метаданные;
/// Base64 в результат не попадает.
/// </summary>
public static class ChatImageAttachmentExtractor
{
    public const string ImageKind = "image";
    public const string UpscaledImageKind = "upscaled_image";
    public const string ScreenshotKind = "screenshot";

    public static IReadOnlyList<ChatMessageAttachmentDraft> ExtractFromToolResults(
        IReadOnlyList<AgentToolResult>? toolResults)
    {
        if (toolResults is not { Count: > 0 })
            return Array.Empty<ChatMessageAttachmentDraft>();

        var drafts = new List<ChatMessageAttachmentDraft>();
        foreach (AgentToolResult result in toolResults)
        {
            if (!result.IsSuccess || string.IsNullOrWhiteSpace(result.Content))
                continue;

            if (string.Equals(result.ToolName, ImageGenerationTool.ToolName, StringComparison.Ordinal))
            {
                if (ImageGenerationTool.TryReadAttachments(
                        result.Content,
                        out IReadOnlyList<ChatMessageAttachmentDraft> generated))
                {
                    drafts.AddRange(generated);
                }
            }
            else if (string.Equals(result.ToolName, UpscaleImageTool.ToolName, StringComparison.Ordinal))
            {
                if (TryReadUpscaleAttachment(result.Content, out ChatMessageAttachmentDraft? upscaled))
                    drafts.Add(upscaled);
            }
            else if (string.Equals(result.ToolName, MusicGenerationTool.ToolName, StringComparison.Ordinal))
            {
                if (MusicGenerationTool.TryReadAttachment(result.Content, out ChatMessageAttachmentDraft music))
                    drafts.Add(music);
            }
            else if (string.Equals(result.ToolName, ComputerTools.ScreenshotToolName, StringComparison.Ordinal))
            {
                if (TryReadScreenshotAttachment(result.Content, out ChatMessageAttachmentDraft screenshot))
                    drafts.Add(screenshot);
            }
        }

        return drafts;
    }

    /// <summary>Разбирает JSON-результат upscale_image: путь к результату и метаданные.</summary>
    public static bool TryReadUpscaleAttachment(
        string content,
        out ChatMessageAttachmentDraft attachment)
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
                success.ValueKind != JsonValueKind.True)
            {
                return false;
            }

            if (!root.TryGetProperty("image_path", out JsonElement pathElement) ||
                pathElement.ValueKind != JsonValueKind.String)
            {
                return false;
            }

            string? path = pathElement.GetString();
            if (string.IsNullOrWhiteSpace(path))
                return false;

            string prompt = string.Empty;
            string negativePrompt = string.Empty;
            int width = 0;
            int height = 0;
            int repeats = 0;
            double scale = 0;
            long seed = -1;
            if (root.TryGetProperty("parameters", out JsonElement parameters) &&
                parameters.ValueKind == JsonValueKind.Object)
            {
                prompt = ReadString(parameters, "prompt") ?? string.Empty;
                negativePrompt = ReadString(parameters, "negative_prompt") ?? string.Empty;
                width = ReadInt(parameters, "output_width") ?? 0;
                height = ReadInt(parameters, "output_height") ?? 0;
                repeats = ReadInt(parameters, "repeats") ?? 0;
                scale = ReadDouble(parameters, "scale") ?? 0;
                seed = ReadLong(parameters, "seed") ?? -1;
            }

            attachment = new ChatMessageAttachmentDraft(
                UpscaledImageKind,
                path,
                prompt,
                negativePrompt,
                width,
                height,
                repeats,
                scale,
                seed);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>Разбирает JSON-результат TakeScreenshot: путь к снимку и размеры.</summary>
    public static bool TryReadScreenshotAttachment(
        string content,
        out ChatMessageAttachmentDraft attachment)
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
                success.ValueKind != JsonValueKind.True)
            {
                return false;
            }

            if (!root.TryGetProperty("image_path", out JsonElement pathElement) ||
                pathElement.ValueKind != JsonValueKind.String)
            {
                return false;
            }

            string? path = pathElement.GetString();
            if (string.IsNullOrWhiteSpace(path))
                return false;

            attachment = new ChatMessageAttachmentDraft(
                ScreenshotKind,
                path,
                "Снимок экрана",
                string.Empty,
                ReadInt(root, "width") ?? 0,
                ReadInt(root, "height") ?? 0,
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
