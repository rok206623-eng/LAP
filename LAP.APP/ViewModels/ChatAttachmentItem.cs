using System.Globalization;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LAP.Core.Conversations;

namespace LAP.APP.ViewModels;

/// <summary>Элемент панели вложений чата: миниатюра изображения, путь и метаданные.</summary>
public sealed class ChatAttachmentItem
{
    public int MessageIndex { get; init; }
    public string FilePath { get; init; } = string.Empty;
    public string FileName { get; init; } = string.Empty;
    public string Metadata { get; init; } = string.Empty;
    public string Tooltip { get; init; } = string.Empty;
    public ImageSource? Thumbnail { get; init; }

    /// <summary>Файл вложения есть на диске: его можно открыть.</summary>
    public bool IsOpenable { get; init; }

    /// <summary>Музыкальное вложение: в чате показывается плеер.</summary>
    public bool IsMusic { get; init; }

    public static ChatAttachmentItem Create(
        int messageIndex,
        ChatMessageAttachment attachment)
    {
        bool isMusic = string.Equals(attachment.Kind, "music", StringComparison.OrdinalIgnoreCase);
        bool isScreenshot = string.Equals(attachment.Kind, "screenshot", StringComparison.OrdinalIgnoreCase);

        string metadata = isMusic
            ? $"Аудио · {Path.GetExtension(attachment.FilePath).TrimStart('.').ToUpperInvariant()}"
            : isScreenshot
                ? $"{attachment.Width}×{attachment.Height} · снимок экрана"
                : $"{attachment.Width}×{attachment.Height}, шаги {attachment.Steps}, " +
                  $"CFG {attachment.CfgScale.ToString("0.##", CultureInfo.InvariantCulture)}, " +
                  $"seed {attachment.Seed}";

        string tooltip = $"Файл: {attachment.FilePath}";
        if (isMusic)
        {
            if (!string.IsNullOrWhiteSpace(attachment.Prompt))
                tooltip += $"\nМодель: {attachment.Prompt}";
        }
        else if (!isScreenshot)
        {
            tooltip += $"\nPrompt: {attachment.Prompt}";
            if (!string.IsNullOrWhiteSpace(attachment.NegativePrompt))
                tooltip += $"\nNegative prompt: {attachment.NegativePrompt}";
        }
        tooltip += $"\n{metadata}";

        return new ChatAttachmentItem
        {
            MessageIndex = messageIndex,
            FilePath = attachment.FilePath,
            FileName = Path.GetFileName(attachment.FilePath),
            Metadata = metadata,
            Tooltip = tooltip,
            Thumbnail = isMusic ? null : TryLoadThumbnail(attachment.FilePath),
            IsOpenable = File.Exists(attachment.FilePath),
            IsMusic = isMusic
        };
    }

    public static ChatAttachmentItem Create(
        int messageIndex,
        ChatMessageAttachmentDraft draft) =>
        Create(
            messageIndex,
            new ChatMessageAttachment(
                Guid.Empty,
                Guid.Empty,
                draft.Kind,
                draft.FilePath,
                draft.Prompt,
                draft.NegativePrompt,
                draft.Width,
                draft.Height,
                draft.Steps,
                draft.CfgScale,
                draft.Seed,
                DateTimeOffset.UtcNow));

    private static ImageSource? TryLoadThumbnail(string filePath)
    {
        try
        {
            if (!File.Exists(filePath))
                return null;

            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.DecodePixelWidth = 300;
            bitmap.UriSource = new Uri(filePath, UriKind.Absolute);
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch
        {
            // Файл недоступен или формат не поддерживается: показываем только метаданные.
            return null;
        }
    }
}
