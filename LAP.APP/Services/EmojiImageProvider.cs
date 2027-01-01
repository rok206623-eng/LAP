using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace LAP.APP.Services;

/// <summary>
/// Рисует смайлики цветными картинками Twemoji. WPF не показывает цветные
/// шрифтовые эмодзи (только монохромные контуры), поэтому знакомые смайлики
/// заменяются маленькими PNG из папки Assets/Emoji. Незнакомый смайлик
/// остаётся обычным текстом и не ломает сообщение.
/// </summary>
internal sealed class EmojiImageProvider
{
    private const string ResourcePrefix = "emoji/";
    private const int VariationSelector = 0xFE0F;
    private const int ZeroWidthJoiner = 0x200D;

    private static readonly HashSet<string> AvailableNames = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, BitmapSource> Images = new(StringComparer.Ordinal);
    private static bool _initialized;

    private static void EnsureInitialized()
    {
        if (_initialized)
            return;

        _initialized = true;
        Assembly assembly = Assembly.GetExecutingAssembly();
        foreach (string name in assembly.GetManifestResourceNames())
        {
            if (!name.StartsWith(ResourcePrefix, StringComparison.Ordinal))
                continue;

            string key = name[ResourcePrefix.Length..];
            if (key.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
                AvailableNames.Add(key[..^4]);
        }
    }

    /// <summary>Есть ли в строке смайлик, для которого подготовлена картинка.</summary>
    public static bool HasImageFor(string text)
    {
        EnsureInitialized();
        if (AvailableNames.Count == 0)
            return false;

        for (int index = 0; index < text.Length;)
        {
            string cluster = ReadCluster(text, index);
            if (cluster.Length == 0)
            {
                index += char.IsSurrogatePair(text, index) ? 2 : 1;
                continue;
            }

            if (AvailableNames.Contains(FileNameFor(cluster)))
                return true;

            index += cluster.Length;
        }

        return false;
    }

    /// <summary>
    /// Добавляет текст в коллекцию inline-элементов. Смайлики с картинкой
    /// становятся <see cref="InlineUIContainer"/>, остальное — обычным текстом.
    /// </summary>
    public static void Append(
        InlineCollection inlines,
        string text,
        FontWeight? fontWeight = null,
        double emojiSize = 16)
    {
        EnsureInitialized();
        if (text.Length == 0)
            return;

        var plain = new System.Text.StringBuilder();

        void FlushPlain()
        {
            if (plain.Length == 0)
                return;
            var run = new Run(plain.ToString());
            if (fontWeight is { } weight)
                run.FontWeight = weight;
            inlines.Add(run);
            plain.Clear();
        }

        int index = 0;
        while (index < text.Length)
        {
            string cluster = ReadCluster(text, index);
            if (cluster.Length > 0)
            {
                BitmapSource? image = TryGetImage(FileNameFor(cluster));
                if (image is not null)
                {
                    FlushPlain();
                    inlines.Add(new InlineUIContainer(CreateEmojiImage(image, emojiSize)));
                    index += cluster.Length;
                    continue;
                }

                plain.Append(cluster);
                index += cluster.Length;
                continue;
            }

            int length = char.IsSurrogatePair(text, index) ? 2 : 1;
            plain.Append(text, index, length);
            index += length;
        }

        FlushPlain();
    }

    /// <summary>Текст с смайликами для TextBlock (переносы строк сохраняются).</summary>
    public static void AppendToTextBlock(TextBlock textBlock, string text, FontWeight? fontWeight = null, double emojiSize = 16)
    {
        string normalized = (text ?? string.Empty)
            .Replace("\r\n", "\n")
            .Replace('\r', '\n');
        string[] lines = normalized.Split('\n');

        for (int i = 0; i < lines.Length; i++)
        {
            if (i > 0)
                textBlock.Inlines.Add(new LineBreak());
            Append(textBlock.Inlines, lines[i], fontWeight, emojiSize);
        }
    }

    private static FrameworkElement CreateEmojiImage(BitmapSource image, double size)
    {
        double width = size;
        if (image.PixelWidth > 0 && image.PixelHeight > 0 && image.PixelWidth != image.PixelHeight)
            width = size * image.PixelWidth / image.PixelHeight;

        return new Image
        {
            Source = image,
            Width = Math.Max(8, width),
            Height = Math.Max(8, size),
            Stretch = Stretch.Uniform,
            Margin = new Thickness(1, 0, 1, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
    }

    private static BitmapSource? TryGetImage(string fileName)
    {
        if (!AvailableNames.Contains(fileName))
            return null;
        if (Images.TryGetValue(fileName, out BitmapSource? cached))
            return cached;

        try
        {
            using Stream? stream = Assembly.GetExecutingAssembly()
                .GetManifestResourceStream(ResourcePrefix + fileName + ".png");
            if (stream is null)
                return null;

            // Только BitmapImage: <see cref="BitmapFrameDecode"/> из потока WPF
            // не может сериализовать для undo-копии RichTextBox, и очистка
            // истории падала с InvalidOperationException.
            var image = new BitmapImage();
            image.BeginInit();
            image.StreamSource = stream;
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.EndInit();
            image.Freeze();
            Images[fileName] = image;
            return image;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Имя файла Twemoji: коды символов через «-», без селектора вариаций.</summary>
    private static string FileNameFor(string cluster)
    {
        var parts = new List<string>();
        for (int index = 0; index < cluster.Length;)
        {
            int code = char.ConvertToUtf32(cluster, index);
            index += char.IsSurrogatePair(cluster, index) ? 2 : 1;
            if (code == VariationSelector)
                continue;
            parts.Add(code.ToString("x", CultureInfo.InvariantCulture));
        }

        return string.Join('-', parts);
    }

    /// <summary>
    /// Возвращает один смайлик от позиции или пустую строку. Учитывает ZWJ-связки,
    /// оттенки кожи, флаги и селектор вариаций.
    /// </summary>
    private static string ReadCluster(string text, int start)
    {
        if (start >= text.Length)
            return string.Empty;

        int index = start;
        int end = ConsumeBase(text, index);
        if (end == index)
            return string.Empty;

        index = end;

        // Флаги: два региональных индикатора подряд.
        if (IsRegionalIndicator(char.ConvertToUtf32(text, start)))
        {
            int next = ConsumeRegionalIndicator(text, index);
            if (next > index)
                index = next;
            return text[start..index];
        }

        while (index < text.Length)
        {
            int code = char.ConvertToUtf32(text, index);
            if (code == VariationSelector)
            {
                index += 1;
                continue;
            }

            if (IsSkinTone(code))
            {
                index += 1;
                continue;
            }

            if (code == ZeroWidthJoiner && index + 1 < text.Length)
            {
                int joined = ConsumeBase(text, index + 1);
                if (joined > index + 1)
                {
                    index = joined;
                    continue;
                }
            }

            break;
        }

        return text[start..index];
    }

    private static int ConsumeBase(string text, int index)
    {
        if (index >= text.Length)
            return index;

        int code = char.ConvertToUtf32(text, index);
        if (!IsEmojiBase(code))
            return index;

        return index + (char.IsSurrogatePair(text, index) ? 2 : 1);
    }

    private static int ConsumeRegionalIndicator(string text, int index)
    {
        if (index >= text.Length)
            return index;

        int code = char.ConvertToUtf32(text, index);
        if (!IsRegionalIndicator(code))
            return index;

        return index + (char.IsSurrogatePair(text, index) ? 2 : 1);
    }

    private static bool IsRegionalIndicator(int code) => code is >= 0x1F1E6 and <= 0x1F1FF;

    private static bool IsSkinTone(int code) => code is >= 0x1F3FB and <= 0x1F3FF;

    private static bool IsEmojiBase(int code) =>
        code is >= 0x1F000 and <= 0x1FAFF ||
        code is >= 0x2190 and <= 0x21FF ||
        code is >= 0x2300 and <= 0x23FF ||
        code is >= 0x2600 and <= 0x27BF ||
        code is >= 0x2900 and <= 0x297F ||
        code is >= 0x2B00 and <= 0x2BFF ||
        code == 0x00A9 ||
        code == 0x00AE ||
        code == 0x2122 ||
        code == 0x2139 ||
        code == 0x3030 ||
        code == 0x303D ||
        code == 0x3297 ||
        code == 0x3299 ||
        IsRegionalIndicator(code) ||
        IsSkinTone(code);
}
