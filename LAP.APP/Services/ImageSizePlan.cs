using System.Text.RegularExpressions;

namespace LAP.APP.Services;

/// <summary>
/// Согласованные размеры для цепочки generate_image → upscale_image:
/// целевое разрешение из запроса пользователя и размер генерации
/// (целевое разрешение, разделённое на <see cref="ScaleFactor"/> по каждой стороне).
/// </summary>
public sealed record ImageSizePlan(
    int TargetWidth,
    int TargetHeight,
    int GenerationWidth,
    int GenerationHeight)
{
    /// <summary>Насколько целевое разрешение больше размера генерации.</summary>
    public const int ScaleFactor = 4;
}

/// <summary>
/// Разбирает явный запрос пользователя («2K 16:9», «Full HD вертикальное», «4K»)
/// в точные размеры. Планировщик работает до вызова инструментов, поэтому Agent
/// получает готовые числа, а инструменты проверяют аргументы модели по плану.
/// Если формат или разрешение не указаны явно, план не создаётся: Agent выбирает
/// подходящий формат по содержанию изображения.
/// </summary>
public static class ImageSizePlanner
{
    private const int MinimumGenerationSide = 64;
    private const int Alignment = 8;

    /// <summary>Явное соотношение сторон, например «16:9», «16x9», «9/16».</summary>
    private static readonly Regex ExplicitRatioPattern = new(
        @"(?<![\d.,])(\d{1,2})\s*[:xх/]\s*(\d{1,2})(?![\d])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SquarePattern = new(
        @"квадрат|square|\b1\s*[:xх/]\s*1\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex PortraitPattern = new(
        @"вертикальн|портрет|portrait|vertical|book\s*cover",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex LandscapePattern = new(
        @"горизонтальн|ландшафт|landscape|horizontal|широкоформатн|широкий\s+формат|панорам",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex UltraHdPattern = new(
        @"\b4\s?k\b|\buhd\b|\b3840\b|\b2160\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex QuadHdPattern = new(
        @"\b2\s?k\b|\bqhd\b|\bwqhd\b|\b1440p?\b|\b2560\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex FullHdPattern = new(
        @"full\s?hd|fullhd|\bfhd\b|\b1920\b|\b1080p?\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex HdPattern = new(
        @"\bhd\b|\b1280\b|\b720p?\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Создаёт план размеров или возвращает null, если запрос не задаёт их явно.</summary>
    public static ImageSizePlan? TryCreate(string? userText)
    {
        if (string.IsNullOrWhiteSpace(userText))
            return null;

        (int Width, int Height)? aspect = TryReadAspect(userText);
        if (aspect is null)
            return null;

        int? targetLongSide = TryReadTargetLongSide(userText);
        if (targetLongSide is null)
            return null;

        (int Width, int Height) ratio = aspect.Value;
        int targetWidth;
        int targetHeight;
        if (ratio.Width == ratio.Height)
        {
            // Квадрат: длинная сторона соответствует 16:9 той же высоты (2K → 1440×1440).
            int side = AlignToMultiple((int)Math.Round(targetLongSide.Value * 9.0 / 16.0));
            targetWidth = side;
            targetHeight = side;
        }
        else if (ratio.Width > ratio.Height)
        {
            targetWidth = AlignToMultiple(targetLongSide.Value);
            targetHeight = AlignToMultiple(
                (int)Math.Round(targetLongSide.Value * (double)ratio.Height / ratio.Width));
        }
        else
        {
            targetHeight = AlignToMultiple(targetLongSide.Value);
            targetWidth = AlignToMultiple(
                (int)Math.Round(targetLongSide.Value * (double)ratio.Width / ratio.Height));
        }

        int generationWidth = targetWidth / ImageSizePlan.ScaleFactor;
        int generationHeight = targetHeight / ImageSizePlan.ScaleFactor;
        if (targetWidth <= 0 || targetHeight <= 0 ||
            generationWidth < MinimumGenerationSide || generationHeight < MinimumGenerationSide)
        {
            return null;
        }

        return new ImageSizePlan(targetWidth, targetHeight, generationWidth, generationHeight);
    }

    /// <summary>Соотношение сторон из запроса пользователя.</summary>
    private static (int Width, int Height)? TryReadAspect(string userText)
    {
        if (SquarePattern.IsMatch(userText))
            return (1, 1);

        Match match = ExplicitRatioPattern.Match(userText);
        if (match.Success)
        {
            int left = int.Parse(match.Groups[1].Value);
            int right = int.Parse(match.Groups[2].Value);
            if (left is >= 1 and <= 32 && right is >= 1 and <= 32)
                return (left, right);
        }

        if (PortraitPattern.IsMatch(userText))
            return (9, 16);
        if (LandscapePattern.IsMatch(userText))
            return (16, 9);

        return null;
    }

    /// <summary>Длинная сторона целевого разрешения из запроса пользователя.</summary>
    private static int? TryReadTargetLongSide(string userText)
    {
        if (UltraHdPattern.IsMatch(userText))
            return 3840;
        if (QuadHdPattern.IsMatch(userText))
            return 2560;
        if (FullHdPattern.IsMatch(userText))
            return 1920;
        if (HdPattern.IsMatch(userText))
            return 1280;

        return null;
    }

    private static int AlignToMultiple(int value) =>
        value <= 0 ? 0 : (int)Math.Round(value / (double)Alignment) * Alignment;
}
