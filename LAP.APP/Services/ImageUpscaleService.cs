using System.Globalization;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LAP.Models.Images;

namespace LAP.APP.Services;

/// <summary>Параметры локального upscale (sd-cli -M upscale) из настроек LAP.</summary>
public sealed record ImageUpscaleServerOptions(
    string ExecutablePath,
    string ModelsDirectory,
    string OutputDirectory);

/// <summary>
/// Запрос на увеличение изображения.
/// Repeats задаёт фиксированное число проходов RealESRGAN (1..4), а
/// TargetWidth/TargetHeight — целевое разрешение: число проходов выбирается
/// автоматически, а результат доводится до целевого размера без искажения
/// пропорций. Параметры Repeats и TargetWidth/TargetHeight не задаются вместе.
/// </summary>
public sealed record ImageUpscaleServiceRequest(
    string ImagePath,
    int? Repeats = null,
    int TileSize = 128,
    int? TargetWidth = null,
    int? TargetHeight = null);

/// <summary>Фактические параметры и метаданные выполненного upscale.</summary>
public sealed record ImageUpscaleParameters(
    string SourcePath,
    string OutputPath,
    string UpscaleModelPath,
    int Repeats,
    int TileSize,
    int Scale,
    int? SourceWidth,
    int? SourceHeight,
    int? OutputWidth,
    int? OutputHeight,
    int? TargetWidth = null,
    int? TargetHeight = null,
    bool ResizePerformed = false);

/// <summary>Структурированный результат upscale изображения.</summary>
public sealed record ImageUpscaleServiceResult(
    bool Success,
    bool Cancelled,
    string? OutputPath,
    ImageUpscaleParameters? Parameters,
    string? ErrorMessage);

/// <summary>
/// Локальный upscale изображений через существующий sd-cli.exe stable-diffusion.cpp
/// (режим -M upscale с ESRGAN-моделью). Процесс выполняется под общей блокировкой
/// <see cref="LocalModelCoordinator"/>, поэтому не создаёт второй менеджер сервера
/// и не запускает параллельную операцию с sd-server.
/// </summary>
public sealed class ImageUpscaleService
{
    private const int MaxRepeats = 4;
    private const int MinTargetDimension = 64;
    private const int MaxTargetDimension = 16384;

    private static readonly HashSet<string> SupportedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".webp", ".bmp"
    };

    private readonly LocalModelCoordinator _coordinator;
    private readonly Func<ImageUpscaleServerOptions> _optionsProvider;
    private readonly StableDiffusionProcess _process = new();

    public ImageUpscaleService(
        LocalModelCoordinator coordinator,
        Func<ImageUpscaleServerOptions> optionsProvider)
    {
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        _optionsProvider = optionsProvider ?? throw new ArgumentNullException(nameof(optionsProvider));
    }

    public async Task<ImageUpscaleServiceResult> UpscaleAsync(
        ImageUpscaleServiceRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (string.IsNullOrWhiteSpace(request.ImagePath))
            return Failure("Не задан путь к исходному изображению.");

        string inputPath;
        try
        {
            inputPath = Path.GetFullPath(request.ImagePath.Trim());
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or System.Security.SecurityException)
        {
            return Failure($"Некорректный путь к изображению: {ex.Message}");
        }

        if (!File.Exists(inputPath))
            return Failure($"Файл изображения не найден: {inputPath}");

        string extension = Path.GetExtension(inputPath);
        if (!SupportedExtensions.Contains(extension))
        {
            string shown = string.IsNullOrEmpty(extension) ? "без расширения" : extension;
            return Failure(
                $"Неподдерживаемый формат изображения «{shown}». Поддерживаются PNG, JPEG, WebP и BMP.");
        }

        long inputLength;
        try
        {
            inputLength = new FileInfo(inputPath).Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return Failure($"Не удалось прочитать файл изображения: {ex.Message}");
        }

        if (inputLength <= 0)
            return Failure("Файл изображения пуст или повреждён.");

        bool hasTarget = request.TargetWidth.HasValue || request.TargetHeight.HasValue;
        if (hasTarget)
        {
            if (request.TargetWidth is null || request.TargetHeight is null)
                return Failure("Целевое разрешение задаётся парой target_width и target_height.");

            if (request.TargetWidth is < MinTargetDimension or > MaxTargetDimension ||
                request.TargetHeight is < MinTargetDimension or > MaxTargetDimension)
            {
                return Failure(
                    $"Целевая ширина и высота должны быть от {MinTargetDimension} до {MaxTargetDimension} пикселей.");
            }

            if (request.Repeats.HasValue)
                return Failure("Укажите либо repeats, либо target_width и target_height, но не оба параметра одновременно.");
        }
        else if (request.Repeats is < 1 or > MaxRepeats)
        {
            return Failure("Повторов upscale должно быть от 1 до 4.");
        }

        if (request.TileSize is < 32 or > 2048)
            return Failure("Размер тайла upscale должен быть от 32 до 2048.");

        if (cancellationToken.IsCancellationRequested)
            return new(false, true, null, null, "Upscale отменён.");

        ImageUpscaleServerOptions options;
        try
        {
            options = _optionsProvider();
        }
        catch (Exception ex)
        {
            return Failure($"Не удалось прочитать настройки upscale: {ex.Message}");
        }

        if (string.IsNullOrWhiteSpace(options.ExecutablePath))
            return Failure("Не указан путь к sd-cli.exe. Укажите его на вкладке «Медиа-серверы».");
        if (!File.Exists(options.ExecutablePath))
            return Failure($"Файл sd-cli не найден: {options.ExecutablePath}");

        string executableName = Path.GetFileNameWithoutExtension(options.ExecutablePath);
        if (executableName.Contains("sd-server", StringComparison.OrdinalIgnoreCase))
        {
            return Failure(
                "Для режима upscale нужен sd-cli.exe (stable-diffusion.cpp), а не sd-server.exe. " +
                "Укажите путь к sd-cli.exe на вкладке «Медиа-серверы».");
        }

        string? upscaleModelPath = FindUpscaleModel(options, options.ExecutablePath);
        if (upscaleModelPath is null)
        {
            return Failure(
                "Не найдена ESRGAN-модель для upscale (например, RealESRGAN_x4.pth). " +
                $"Поместите её в каталог моделей sd-server: {options.ModelsDirectory}");
        }

        if (string.IsNullOrWhiteSpace(options.OutputDirectory))
            return Failure("Не указан каталог для сохранения изображений.");

        string outputDirectory;
        try
        {
            outputDirectory = Path.GetFullPath(options.OutputDirectory);
            Directory.CreateDirectory(outputDirectory);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return Failure($"Некорректный или недоступный каталог сохранения изображений: {ex.Message}");
        }

        string outputPath = CreateUniqueOutputPath(outputDirectory);
        (int? sourceWidth, int? sourceHeight) = TryReadDimensions(inputPath);
        int modelScale = GetModelScale(upscaleModelPath);
        int repeats;
        int? finalWidth = null;
        int? finalHeight = null;

        if (hasTarget)
        {
            if (sourceWidth is null || sourceHeight is null)
                return Failure("Не удалось определить размеры исходного изображения для расчёта целевого разрешения.");

            // Итоговый файл должен иметь точное целевое разрешение из запроса.
            // Промежуточный результат ESRGAN может не совпасть с целью по одной
            // стороне (например 2504×1440), поэтому финальное масштабирование
            // доводит файл ровно до targetWidth×targetHeight.
            finalWidth = request.TargetWidth!.Value;
            finalHeight = request.TargetHeight!.Value;

            repeats = CalculateUpscaleRepeats(
                sourceWidth.Value,
                sourceHeight.Value,
                finalWidth.Value,
                finalHeight.Value,
                modelScale);
            if (repeats < 0)
            {
                (long maxWidth, long maxHeight) = MaxDimensions(
                    sourceWidth.Value,
                    sourceHeight.Value,
                    modelScale,
                    MaxRepeats);
                return Failure(
                    $"Целевое разрешение {request.TargetWidth}×{request.TargetHeight} слишком велико: " +
                    $"для исходного изображения {sourceWidth}×{sourceHeight} и модели с увеличением {modelScale}x " +
                    $"максимум {MaxRepeats} прохода даёт {maxWidth}×{maxHeight}.");
            }
        }
        else
        {
            repeats = request.Repeats ?? 1;
        }

        int scale = 1;
        for (int pass = 0; pass < repeats; pass++)
            scale *= modelScale;

        var parameters = new ImageUpscaleParameters(
            inputPath,
            outputPath,
            upscaleModelPath,
            repeats,
            request.TileSize,
            scale,
            sourceWidth,
            sourceHeight,
            null,
            null,
            hasTarget ? request.TargetWidth : null,
            hasTarget ? request.TargetHeight : null,
            false);

        // Целевое разрешение не больше исходного: проходы ESRGAN не нужны,
        // выполняется только изменение размера до точного целевого значения.
        if (hasTarget && repeats == 0)
        {
            if (!TryResizeImage(inputPath, outputPath, finalWidth!.Value, finalHeight!.Value, out string? resizeError))
            {
                DeleteFileIfExists(outputPath);
                return new(false, false, null, parameters, resizeError);
            }

            (int? resizedWidth, int? resizedHeight) = TryReadDimensions(outputPath);
            return new(
                true,
                false,
                outputPath,
                parameters with
                {
                    OutputWidth = resizedWidth,
                    OutputHeight = resizedHeight,
                    ResizePerformed = true
                },
                null);
        }

        string processOutputPath = outputPath;
        string? intermediatePath = null;
        if (hasTarget)
        {
            intermediatePath = outputPath + ".tmp.png";
            processOutputPath = intermediatePath;
        }

        SdServerOperationResult<ImageGenerationResult> operationResult;
        try
        {
            operationResult = await _coordinator.ExecuteWithImageProcessAsync(
                token => _process.UpscaleAsync(
                    options.ExecutablePath,
                    inputPath,
                    upscaleModelPath,
                    repeats,
                    request.TileSize,
                    processOutputPath,
                    token),
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            DeleteFileIfExists(intermediatePath);
            return new(false, true, null, parameters, "Upscale отменён.");
        }
        catch (Exception ex)
        {
            DeleteFileIfExists(intermediatePath);
            return new(false, false, null, parameters, $"Ошибка upscale изображения: {ex.Message}");
        }

        if (operationResult.Outcome == SdServerOperationOutcome.Cancelled)
        {
            DeleteFileIfExists(intermediatePath);
            return new(false, true, null, parameters, operationResult.ErrorMessage ?? "Upscale отменён.");
        }

        ImageGenerationResult? processResult = operationResult.Value;
        if (operationResult.Outcome == SdServerOperationOutcome.Failed || processResult is null)
        {
            DeleteFileIfExists(intermediatePath);
            return new(
                false,
                false,
                null,
                parameters,
                operationResult.ErrorMessage ?? processResult?.Error ?? "Не удалось выполнить upscale изображения.");
        }

        if (processResult.Cancelled)
        {
            DeleteFileIfExists(intermediatePath);
            return new(false, true, null, parameters, processResult.Error ?? "Upscale отменён.");
        }

        if (!string.IsNullOrWhiteSpace(processResult.Error))
        {
            DeleteFileIfExists(intermediatePath);
            return new(false, false, null, parameters, processResult.Error);
        }

        if (!File.Exists(processOutputPath) || new FileInfo(processOutputPath).Length == 0)
        {
            DeleteFileIfExists(intermediatePath);
            return new(false, false, null, parameters, $"Файл результата upscale не создан: {outputPath}");
        }

        bool resizePerformed = false;
        if (hasTarget && intermediatePath is not null)
        {
            (int? producedWidth, int? producedHeight) = TryReadDimensions(intermediatePath);
            if (producedWidth == finalWidth && producedHeight == finalHeight)
            {
                try
                {
                    File.Move(intermediatePath, outputPath, overwrite: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
                {
                    DeleteFileIfExists(intermediatePath);
                    return new(false, false, null, parameters, $"Не удалось сохранить результат upscale: {ex.Message}");
                }
            }
            else
            {
                bool resized = TryResizeImage(
                    intermediatePath,
                    outputPath,
                    finalWidth!.Value,
                    finalHeight!.Value,
                    out string? resizeError);
                DeleteFileIfExists(intermediatePath);
                if (!resized)
                {
                    DeleteFileIfExists(outputPath);
                    return new(false, false, null, parameters, resizeError);
                }

                resizePerformed = true;
            }
        }

        if (!File.Exists(outputPath) || new FileInfo(outputPath).Length == 0)
            return new(false, false, null, parameters, $"Файл результата upscale не создан: {outputPath}");

        (int? outputWidth, int? outputHeight) = TryReadDimensions(outputPath);
        ImageUpscaleParameters completed = parameters with
        {
            OutputWidth = outputWidth,
            OutputHeight = outputHeight,
            ResizePerformed = resizePerformed
        };
        return new(true, false, outputPath, completed, null);
    }

    private static ImageUpscaleServiceResult Failure(string message) =>
        new(false, false, null, null, message);

    /// <summary>
    /// Возвращает минимальное число проходов ESRGAN (0..MaxRepeats), при котором
    /// результат достаточно близок к целевому размеру, или -1, если проходов
    /// не хватает. Финальное масштабирование доводит файл до точных размеров.
    /// </summary>
    internal static int CalculateUpscaleRepeats(
        int sourceWidth,
        int sourceHeight,
        int targetWidth,
        int targetHeight,
        int modelScale)
    {
        if (modelScale < 2)
            modelScale = 4;

        // Достаточно, чтобы ESRGAN покрыл не менее 80% целевого размера:
        // остаток (в обе стороны) доводит финальное масштабирование.
        const double MinimumCoverage = 0.8;

        long width = sourceWidth;
        long height = sourceHeight;
        for (int repeats = 0; repeats <= MaxRepeats; repeats++)
        {
            double coverage = Math.Min(
                (double)width / targetWidth,
                (double)height / targetHeight);
            if (coverage >= MinimumCoverage)
                return repeats;

            if (repeats == MaxRepeats)
                break;

            width *= modelScale;
            height *= modelScale;
        }

        return -1;
    }

    private static (long Width, long Height) MaxDimensions(
        int width,
        int height,
        int modelScale,
        int repeats)
    {
        long w = width;
        long h = height;
        for (int pass = 0; pass < repeats; pass++)
        {
            w *= modelScale;
            h *= modelScale;
        }

        return (w, h);
    }

    private static string? FindUpscaleModel(ImageUpscaleServerOptions options, string executablePath)
    {
        var directories = new List<string>();
        void AddDirectory(string? directory)
        {
            if (string.IsNullOrWhiteSpace(directory))
                return;

            try
            {
                string full = Path.GetFullPath(directory);
                if (Directory.Exists(full) &&
                    !directories.Contains(full, StringComparer.OrdinalIgnoreCase))
                {
                    directories.Add(full);
                }
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or System.Security.SecurityException)
            {
            }
        }

        if (!string.IsNullOrWhiteSpace(options.ModelsDirectory))
        {
            AddDirectory(options.ModelsDirectory);
            AddDirectory(Path.Combine(options.ModelsDirectory, "upscale_models"));
        }

        string? executableDirectory = Path.GetDirectoryName(executablePath);
        AddDirectory(executableDirectory);
        if (!string.IsNullOrWhiteSpace(executableDirectory))
            AddDirectory(Path.Combine(executableDirectory, "upscale_models"));

        var candidates = new List<string>();
        foreach (string directory in directories)
        {
            string[] files;
            try
            {
                files = Directory.GetFiles(directory, "*", SearchOption.TopDirectoryOnly);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                continue;
            }

            foreach (string file in files)
            {
                string extension = Path.GetExtension(file);
                if (!string.Equals(extension, ".pth", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(extension, ".safetensors", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(extension, ".gguf", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string name = Path.GetFileNameWithoutExtension(file);
                if (name.Contains("esrgan", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("upscale", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("swinir", StringComparison.OrdinalIgnoreCase))
                {
                    candidates.Add(file);
                }
            }
        }

        if (candidates.Count == 0)
            return null;

        return candidates
            .OrderBy(ScoreUpscaleModel)
            .ThenBy(path => path, StringComparer.OrdinalIgnoreCase)
            .First();
    }

    private static int ScoreUpscaleModel(string path)
    {
        string name = Path.GetFileName(path);
        int score = 0;
        if (name.Contains("esrgan", StringComparison.OrdinalIgnoreCase))
            score -= 50;
        if (name.Contains("real", StringComparison.OrdinalIgnoreCase))
            score -= 20;
        if (name.Contains("x4", StringComparison.OrdinalIgnoreCase))
            score -= 10;
        if (string.Equals(Path.GetExtension(path), ".pth", StringComparison.OrdinalIgnoreCase))
            score -= 5;
        return score;
    }

    private static int GetModelScale(string modelPath)
    {
        string name = Path.GetFileNameWithoutExtension(modelPath);
        if (name.Contains("x8", StringComparison.OrdinalIgnoreCase))
            return 8;
        if (name.Contains("x2", StringComparison.OrdinalIgnoreCase))
            return 2;
        return 4;
    }

    private static string CreateUniqueOutputPath(string outputDirectory)
    {
        for (int attempt = 0; attempt < 10; attempt++)
        {
            string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            string token = Guid.NewGuid().ToString("N")[..8];
            string candidate = Path.Combine(outputDirectory, $"sd-upscale-{stamp}-{token}.png");
            if (!File.Exists(candidate))
                return candidate;
        }

        return Path.Combine(
            outputDirectory,
            $"sd-upscale-{DateTime.Now:yyyyMMdd-HHmmssfff}-{Guid.NewGuid():N}.png");
    }

    /// <summary>
    /// Изменяет размер изображения до точных targetWidth×targetHeight с
    /// высококачественной интерполяцией WPF и сохраняет PNG. Пропорции
    /// рассчитываются заранее в <see cref="FitWithinTarget"/>, поэтому искажения нет.
    /// </summary>
    private static bool TryResizeImage(
        string inputPath,
        string outputPath,
        int targetWidth,
        int targetHeight,
        out string? error)
    {
        error = null;
        try
        {
            using FileStream stream = new(inputPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            BitmapDecoder decoder = BitmapDecoder.Create(
                stream,
                BitmapCreateOptions.IgnoreColorProfile,
                BitmapCacheOption.OnLoad);
            if (decoder.Frames.Count == 0)
            {
                error = $"Не удалось прочитать изображение для изменения размера: {inputPath}";
                return false;
            }

            BitmapSource frame = decoder.Frames[0];
            BitmapSource scaled = frame;
            if (frame.PixelWidth != targetWidth || frame.PixelHeight != targetHeight)
            {
                double scaleX = (double)targetWidth / frame.PixelWidth;
                double scaleY = (double)targetHeight / frame.PixelHeight;
                scaled = new TransformedBitmap(frame, new ScaleTransform(scaleX, scaleY));

                // TransformedBitmap округляет размеры вверх; если получилось на
                // пиксель больше, повторяем с точной поправкой масштаба.
                for (int attempt = 0;
                     attempt < 2 && (scaled.PixelWidth != targetWidth || scaled.PixelHeight != targetHeight);
                     attempt++)
                {
                    scaleX *= (double)targetWidth / scaled.PixelWidth;
                    scaleY *= (double)targetHeight / scaled.PixelHeight;
                    scaled = new TransformedBitmap(frame, new ScaleTransform(scaleX, scaleY));
                }
            }

            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(scaled));
            using FileStream output = new(outputPath, FileMode.Create, FileAccess.Write, FileShare.None);
            encoder.Save(output);
            return true;
        }
        catch (Exception ex) when (
            ex is IOException or UnauthorizedAccessException or NotSupportedException or
                InvalidOperationException or ArgumentException or OutOfMemoryException or
                System.Runtime.InteropServices.COMException)
        {
            error = $"Не удалось изменить размер изображения до {targetWidth}×{targetHeight}: {ex.Message}";
            return false;
        }
    }

    private static void DeleteFileIfExists(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;

        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
        }
    }

    private static (int? Width, int? Height) TryReadDimensions(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            BitmapDecoder decoder = BitmapDecoder.Create(
                stream,
                BitmapCreateOptions.DelayCreation,
                BitmapCacheOption.None);
            if (decoder.Frames.Count == 0)
                return (null, null);

            BitmapFrame frame = decoder.Frames[0];
            return (frame.PixelWidth, frame.PixelHeight);
        }
        catch (Exception)
        {
            // Размеры — дополнительная метаинформация и не должны ломать сам upscale.
            return (null, null);
        }
    }
}
