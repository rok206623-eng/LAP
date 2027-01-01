using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text.Json;

namespace LAP.Models.Images;

/// <summary>Результат ожидания задания sd-server и сохранения его изображений.</summary>
public sealed record StableDiffusionJobSaveResult(
    bool Completed,
    bool Cancelled,
    IReadOnlyList<string> ImagePaths,
    string? ErrorMessage);

/// <summary>
/// Сохраняет оригинальные результаты заданий изображений sd-server в каталог LAP.
/// Web UI (Studio) не пишет файлы на диск сервера: результат задания приходит в
/// GET /sdcpp/v1/jobs/{id} как base64 исходного закодированного файла (PNG/JPEG/WebP).
/// Адаптер опрашивает задание через API и записывает байты без повторного кодирования.
/// </summary>
public sealed class StableDiffusionImageSaveAdapter : IDisposable
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(750);

    private readonly HttpClient _httpClient = new() { Timeout = TimeSpan.FromSeconds(30) };
    private readonly object _gate = new();
    private readonly HashSet<string> _trackedJobs = new(StringComparer.Ordinal);

    private CancellationTokenSource? _lifetime;
    private Uri? _baseAddress;
    private string? _outputDirectory;
    private bool _disposed;

    /// <summary>Путь к сохранённому файлу.</summary>
    public event EventHandler<string>? ImageSaved;

    /// <summary>Текст ошибки сохранения или получения результата.</summary>
    public event EventHandler<string>? SaveFailed;

    /// <summary>Начинает приём заданий от сервера по адресу <paramref name="baseAddress"/>.</summary>
    public void Attach(Uri baseAddress, string outputDirectory, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(baseAddress);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputDirectory);

        lock (_gate)
        {
            if (_disposed)
                return;

            _lifetime?.Cancel();
            _lifetime?.Dispose();
            _lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _baseAddress = baseAddress;
            _outputDirectory = outputDirectory;
            _trackedJobs.Clear();
        }
    }

    /// <summary>Останавливает приём заданий (при остановке сервера или закрытии LAP).</summary>
    public void Detach()
    {
        lock (_gate)
        {
            _lifetime?.Cancel();
            _lifetime?.Dispose();
            _lifetime = null;
            _baseAddress = null;
            _outputDirectory = null;
            _trackedJobs.Clear();
        }
    }

    /// <summary>Берёт задание в обработку. Повторный вызов для того же ID не создаёт дубликатов.</summary>
    public void TrackJob(string jobId)
    {
        if (string.IsNullOrWhiteSpace(jobId))
            return;

        Uri baseAddress;
        string outputDirectory;
        CancellationToken token;

        lock (_gate)
        {
            if (_disposed || _lifetime is null || _baseAddress is null ||
                string.IsNullOrWhiteSpace(_outputDirectory))
            {
                return;
            }

            token = _lifetime.Token;
            if (token.IsCancellationRequested)
                return;

            if (!_trackedJobs.Add(jobId))
                return;

            baseAddress = _baseAddress;
            outputDirectory = _outputDirectory;
        }

        _ = Task.Run(() => PollAndSaveAsync(jobId, baseAddress, outputDirectory, token));
    }

    /// <summary>
    /// Ожидает завершения задания и сохраняет его изображения в <paramref name="outputDirectory"/>.
    /// Использует тот же опрос GET /sdcpp/v1/jobs/{id} и то же сохранение файлов, что и TrackJob.
    /// </summary>
    public async Task<StableDiffusionJobSaveResult> WaitForJobAndSaveAsync(
        string jobId,
        Uri baseAddress,
        string outputDirectory,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobId);
        ArgumentNullException.ThrowIfNull(baseAddress);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputDirectory);

        try
        {
            Uri pollUri = new(baseAddress, "/sdcpp/v1/jobs/" + Uri.EscapeDataString(jobId));
            int consecutiveServerErrors = 0;

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using HttpResponseMessage response = await _httpClient.GetAsync(
                    pollUri,
                    HttpCompletionOption.ResponseHeadersRead,
                    cancellationToken).ConfigureAwait(false);

                if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
                {
                    return new StableDiffusionJobSaveResult(
                        false,
                        false,
                        Array.Empty<string>(),
                        $"Задание {jobId} больше не доступно на сервере (HTTP {(int)response.StatusCode}).");
                }

                if (!response.IsSuccessStatusCode)
                {
                    if ((int)response.StatusCode >= 500 && consecutiveServerErrors < 5)
                    {
                        consecutiveServerErrors++;
                        await Task.Delay(PollInterval, cancellationToken).ConfigureAwait(false);
                        continue;
                    }

                    return new StableDiffusionJobSaveResult(
                        false,
                        false,
                        Array.Empty<string>(),
                        $"Сервер вернул HTTP {(int)response.StatusCode} при опросе задания {jobId}.");
                }

                consecutiveServerErrors = 0;
                string json = await response.Content
                    .ReadAsStringAsync(cancellationToken)
                    .ConfigureAwait(false);

                if (!TryReadJob(json, out string? status, out string? kind))
                {
                    return new StableDiffusionJobSaveResult(
                        false,
                        false,
                        Array.Empty<string>(),
                        $"Не удалось разобрать ответ сервера для задания {jobId}.");
                }

                if (kind is not null && !string.Equals(kind, "img_gen", StringComparison.Ordinal))
                {
                    return new StableDiffusionJobSaveResult(
                        false,
                        false,
                        Array.Empty<string>(),
                        $"Задание {jobId} имеет неподдерживаемый тип '{kind}'.");
                }

                if (string.Equals(status, "completed", StringComparison.Ordinal))
                {
                    return await SaveCompletedJobForResultAsync(
                        jobId,
                        json,
                        outputDirectory,
                        cancellationToken).ConfigureAwait(false);
                }

                if (string.Equals(status, "failed", StringComparison.Ordinal))
                {
                    string? serverError = TryReadJobError(json);
                    return new StableDiffusionJobSaveResult(
                        false,
                        false,
                        Array.Empty<string>(),
                        serverError ?? $"Задание {jobId} завершилось с ошибкой.");
                }

                if (string.Equals(status, "cancelled", StringComparison.Ordinal))
                {
                    return new StableDiffusionJobSaveResult(
                        false,
                        true,
                        Array.Empty<string>(),
                        $"Задание {jobId} отменено.");
                }

                await Task.Delay(PollInterval, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new StableDiffusionJobSaveResult(
                false,
                true,
                Array.Empty<string>(),
                $"Ожидание задания {jobId} отменено.");
        }
        catch (Exception ex)
        {
            return new StableDiffusionJobSaveResult(
                false,
                false,
                Array.Empty<string>(),
                $"Ошибка получения результата задания {jobId}: {ex.Message}");
        }
    }

    /// <summary>Достаёт ID задания из ответа POST /sdcpp/v1/img_gen (HTTP 202).</summary>
    public static string? TryReadJobId(string responseJson)
    {
        if (string.IsNullOrWhiteSpace(responseJson))
            return null;

        try
        {
            using JsonDocument document = JsonDocument.Parse(responseJson);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;

            if (!root.TryGetProperty("id", out JsonElement idElement) ||
                idElement.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            string? id = idElement.GetString();
            if (string.IsNullOrWhiteSpace(id))
                return null;

            if (root.TryGetProperty("kind", out JsonElement kindElement) &&
                kindElement.ValueKind == JsonValueKind.String &&
                !string.Equals(kindElement.GetString(), "img_gen", StringComparison.Ordinal))
            {
                return null;
            }

            return id;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;

            _disposed = true;
            _lifetime?.Cancel();
            _lifetime?.Dispose();
            _lifetime = null;
            _baseAddress = null;
            _outputDirectory = null;
            _trackedJobs.Clear();
        }

        _httpClient.Dispose();
    }

    private async Task PollAndSaveAsync(
        string jobId,
        Uri baseAddress,
        string outputDirectory,
        CancellationToken cancellationToken)
    {
        try
        {
            Uri pollUri = new(baseAddress, "/sdcpp/v1/jobs/" + Uri.EscapeDataString(jobId));
            int consecutiveServerErrors = 0;

            while (!cancellationToken.IsCancellationRequested)
            {
                using HttpResponseMessage response = await _httpClient.GetAsync(
                    pollUri,
                    HttpCompletionOption.ResponseHeadersRead,
                    cancellationToken).ConfigureAwait(false);

                if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
                {
                    ReportFailure(
                        jobId,
                        $"Задание {jobId} больше не доступно на сервере (HTTP {(int)response.StatusCode}).");
                    return;
                }

                if (!response.IsSuccessStatusCode)
                {
                    if ((int)response.StatusCode >= 500 && consecutiveServerErrors < 5)
                    {
                        consecutiveServerErrors++;
                        await Task.Delay(PollInterval, cancellationToken).ConfigureAwait(false);
                        continue;
                    }

                    ReportFailure(
                        jobId,
                        $"Сервер вернул HTTP {(int)response.StatusCode} при опросе задания {jobId}.");
                    return;
                }

                consecutiveServerErrors = 0;
                string json = await response.Content
                    .ReadAsStringAsync(cancellationToken)
                    .ConfigureAwait(false);

                if (!TryReadJob(json, out string? status, out string? kind))
                {
                    ReportFailure(jobId, $"Не удалось разобрать ответ сервера для задания {jobId}.");
                    return;
                }

                if (!string.Equals(kind, "img_gen", StringComparison.Ordinal))
                    return;

                if (string.Equals(status, "completed", StringComparison.Ordinal))
                {
                    await SaveCompletedJobAsync(jobId, json, outputDirectory, cancellationToken)
                        .ConfigureAwait(false);
                    return;
                }

                if (string.Equals(status, "failed", StringComparison.Ordinal) ||
                    string.Equals(status, "cancelled", StringComparison.Ordinal))
                {
                    // Отменённые и неуспешные задания не имеют результата для сохранения.
                    return;
                }

                await Task.Delay(PollInterval, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Остановка сервера или закрытие LAP.
        }
        catch (Exception ex)
        {
            ReportFailure(jobId, $"Ошибка получения результата задания {jobId}: {ex.Message}");
        }
    }

    private static bool TryReadJob(string json, out string? status, out string? kind)
    {
        status = null;
        kind = null;

        try
        {
            using JsonDocument document = JsonDocument.Parse(json);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return false;

            if (root.TryGetProperty("status", out JsonElement statusElement) &&
                statusElement.ValueKind == JsonValueKind.String)
            {
                status = statusElement.GetString();
            }

            if (root.TryGetProperty("kind", out JsonElement kindElement) &&
                kindElement.ValueKind == JsonValueKind.String)
            {
                kind = kindElement.GetString();
            }

            return status is not null;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string? TryReadJobError(string json)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(json);
            JsonElement root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object &&
                root.TryGetProperty("error", out JsonElement error) &&
                error.ValueKind == JsonValueKind.Object &&
                error.TryGetProperty("message", out JsonElement message) &&
                message.ValueKind == JsonValueKind.String)
            {
                return message.GetString();
            }
        }
        catch (JsonException)
        {
        }

        return null;
    }

    private async Task<StableDiffusionJobSaveResult> SaveCompletedJobForResultAsync(
        string jobId,
        string json,
        string outputDirectory,
        CancellationToken cancellationToken)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement root = document.RootElement;
        if (!root.TryGetProperty("result", out JsonElement result) ||
            result.ValueKind != JsonValueKind.Object)
        {
            return new StableDiffusionJobSaveResult(
                false,
                false,
                Array.Empty<string>(),
                $"Задание {jobId} завершено, но результат отсутствует.");
        }

        string? outputFormat = null;
        if (result.TryGetProperty("output_format", out JsonElement formatElement) &&
            formatElement.ValueKind == JsonValueKind.String)
        {
            outputFormat = formatElement.GetString();
        }

        if (!result.TryGetProperty("images", out JsonElement images) ||
            images.ValueKind != JsonValueKind.Array ||
            images.GetArrayLength() == 0)
        {
            return new StableDiffusionJobSaveResult(
                false,
                false,
                Array.Empty<string>(),
                $"Задание {jobId} завершено, но в результате нет изображений.");
        }

        try
        {
            Directory.CreateDirectory(outputDirectory);
        }
        catch (Exception ex) when (IsFileSystemException(ex))
        {
            return new StableDiffusionJobSaveResult(
                false,
                false,
                Array.Empty<string>(),
                $"Не удалось создать каталог сохранения «{outputDirectory}»: {ex.Message}");
        }

        var savedPaths = new List<string>();
        var errors = new List<string>();
        int position = 0;
        foreach (JsonElement image in images.EnumerateArray())
        {
            cancellationToken.ThrowIfCancellationRequested();

            int index = position;
            if (image.ValueKind == JsonValueKind.Object &&
                image.TryGetProperty("index", out JsonElement indexElement) &&
                indexElement.ValueKind == JsonValueKind.Number &&
                indexElement.TryGetInt32(out int parsedIndex))
            {
                index = parsedIndex;
            }

            position++;
            if (image.ValueKind != JsonValueKind.Object ||
                !image.TryGetProperty("b64_json", out JsonElement b64Element) ||
                b64Element.ValueKind != JsonValueKind.String)
            {
                errors.Add($"В результате задания {jobId} нет изображения #{index}.");
                continue;
            }

            string? base64 = NormalizeBase64(b64Element.GetString());
            if (base64 is null)
            {
                errors.Add($"В результате задания {jobId} пустые данные изображения #{index}.");
                continue;
            }

            byte[] bytes;
            try
            {
                bytes = Convert.FromBase64String(base64);
            }
            catch (FormatException ex)
            {
                errors.Add($"Некорректные данные изображения #{index} задания {jobId}: {ex.Message}");
                continue;
            }

            if (bytes.Length == 0)
            {
                errors.Add($"В результате задания {jobId} пустое изображение #{index}.");
                continue;
            }

            string? savedPath;
            try
            {
                savedPath = await TryWriteFileAsync(
                    outputDirectory,
                    jobId,
                    index,
                    bytes,
                    outputFormat,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return new StableDiffusionJobSaveResult(
                    false,
                    true,
                    savedPaths,
                    $"Сохранение изображения задания {jobId} отменено.");
            }

            if (savedPath is null)
            {
                errors.Add($"Не удалось сохранить изображение #{index} задания {jobId}.");
                continue;
            }

            savedPaths.Add(savedPath);
            ImageSaved?.Invoke(this, savedPath);
        }

        if (savedPaths.Count == 0)
        {
            return new StableDiffusionJobSaveResult(
                false,
                false,
                savedPaths,
                errors.Count > 0
                    ? string.Join(" ", errors)
                    : $"Задание {jobId} не сохранило ни одного изображения.");
        }

        return new StableDiffusionJobSaveResult(
            true,
            false,
            savedPaths,
            errors.Count > 0 ? string.Join(" ", errors) : null);
    }

    private async Task SaveCompletedJobAsync(
        string jobId,
        string json,
        string outputDirectory,
        CancellationToken cancellationToken)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement root = document.RootElement;

        if (!root.TryGetProperty("result", out JsonElement result) ||
            result.ValueKind != JsonValueKind.Object)
        {
            ReportFailure(jobId, $"Задание {jobId} завершено, но результат отсутствует.");
            return;
        }

        string? outputFormat = null;
        if (result.TryGetProperty("output_format", out JsonElement formatElement) &&
            formatElement.ValueKind == JsonValueKind.String)
        {
            outputFormat = formatElement.GetString();
        }

        if (!result.TryGetProperty("images", out JsonElement images) ||
            images.ValueKind != JsonValueKind.Array ||
            images.GetArrayLength() == 0)
        {
            ReportFailure(jobId, $"Задание {jobId} завершено, но в результате нет изображений.");
            return;
        }

        try
        {
            Directory.CreateDirectory(outputDirectory);
        }
        catch (Exception ex) when (IsFileSystemException(ex))
        {
            ReportFailure(
                jobId,
                $"Не удалось создать каталог сохранения «{outputDirectory}»: {ex.Message}");
            return;
        }

        int position = 0;
        foreach (JsonElement image in images.EnumerateArray())
        {
            cancellationToken.ThrowIfCancellationRequested();

            int index = position;
            if (image.ValueKind == JsonValueKind.Object &&
                image.TryGetProperty("index", out JsonElement indexElement) &&
                indexElement.ValueKind == JsonValueKind.Number &&
                indexElement.TryGetInt32(out int parsedIndex))
            {
                index = parsedIndex;
            }

            position++;

            if (image.ValueKind != JsonValueKind.Object ||
                !image.TryGetProperty("b64_json", out JsonElement b64Element) ||
                b64Element.ValueKind != JsonValueKind.String)
            {
                ReportFailure(jobId, $"В результате задания {jobId} нет изображения #{index}.");
                continue;
            }

            string? base64 = NormalizeBase64(b64Element.GetString());
            if (base64 is null)
            {
                ReportFailure(jobId, $"В результате задания {jobId} пустые данные изображения #{index}.");
                continue;
            }

            byte[] bytes;
            try
            {
                bytes = Convert.FromBase64String(base64);
            }
            catch (FormatException ex)
            {
                ReportFailure(
                    jobId,
                    $"Некорректные данные изображения #{index} задания {jobId}: {ex.Message}");
                continue;
            }

            if (bytes.Length == 0)
            {
                ReportFailure(jobId, $"В результате задания {jobId} пустое изображение #{index}.");
                continue;
            }

            string? savedPath = await TryWriteFileAsync(
                outputDirectory,
                jobId,
                index,
                bytes,
                outputFormat,
                cancellationToken).ConfigureAwait(false);

            if (savedPath is not null)
                ImageSaved?.Invoke(this, savedPath);
        }
    }

    private async Task<string?> TryWriteFileAsync(
        string outputDirectory,
        string jobId,
        int index,
        byte[] bytes,
        string? outputFormat,
        CancellationToken cancellationToken)
    {
        string extension = DetectExtension(bytes, outputFormat);
        string safeJobId = SanitizeFileName(jobId);
        string timestamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        string baseName = $"sd-{timestamp}-{safeJobId}-{index.ToString(CultureInfo.InvariantCulture)}";

        for (int attempt = 0; attempt < 1000; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            string fileName = attempt == 0 ? baseName + extension : $"{baseName}-{attempt}{extension}";
            string path = Path.Combine(outputDirectory, fileName);

            try
            {
                var options = new FileStreamOptions
                {
                    Mode = FileMode.CreateNew,
                    Access = FileAccess.Write,
                    Share = FileShare.None,
                    Options = FileOptions.Asynchronous
                };

                await using (FileStream stream = new(path, options))
                {
                    await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
                }

                return path;
            }
            catch (IOException) when (File.Exists(path))
            {
                // Имя уже занято: пробуем следующий суффикс, файл не перезаписываем.
            }
            catch (OperationCanceledException)
            {
                TryDeletePartialFile(path);
                throw;
            }
            catch (Exception ex) when (IsFileSystemException(ex))
            {
                TryDeletePartialFile(path);
                ReportFailure(jobId, $"Не удалось сохранить изображение в «{path}»: {ex.Message}");
                return null;
            }
        }

        ReportFailure(jobId, $"Не удалось подобрать свободное имя файла в «{outputDirectory}».");
        return null;
    }

    private static string? NormalizeBase64(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        string trimmed = value.Trim();
        if (trimmed.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            int comma = trimmed.IndexOf(',');
            if (comma < 0)
                return null;

            trimmed = trimmed[(comma + 1)..];
        }

        return trimmed.Length == 0 ? null : trimmed;
    }

    /// <summary>Формат файла определяется по сигнатуре байтов; output_format — запасной вариант.</summary>
    private static string DetectExtension(byte[] bytes, string? outputFormat)
    {
        if (bytes.Length >= 8 &&
            bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47)
        {
            return ".png";
        }

        if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
            return ".jpg";

        if (bytes.Length >= 12 &&
            bytes[0] == (byte)'R' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F' && bytes[3] == (byte)'F' &&
            bytes[8] == (byte)'W' && bytes[9] == (byte)'E' && bytes[10] == (byte)'B' && bytes[11] == (byte)'P')
        {
            return ".webp";
        }

        if (!string.IsNullOrWhiteSpace(outputFormat))
        {
            switch (outputFormat.Trim().ToLowerInvariant())
            {
                case "png":
                    return ".png";
                case "jpg":
                case "jpeg":
                    return ".jpg";
                case "webp":
                    return ".webp";
            }
        }

        return ".img";
    }

    private static string SanitizeFileName(string value)
    {
        Span<char> buffer = stackalloc char[Math.Min(value.Length, 48)];
        int length = 0;
        foreach (char symbol in value)
        {
            if (length >= buffer.Length)
                break;

            buffer[length++] = char.IsLetterOrDigit(symbol) || symbol is '-' or '_'
                ? symbol
                : '_';
        }

        return length == 0 ? "job" : new string(buffer[..length]);
    }

    private static void TryDeletePartialFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception ex) when (IsFileSystemException(ex))
        {
            // Файл не удалось удалить; ошибка записи уже зафиксирована.
        }
    }

    private static bool IsFileSystemException(Exception exception) =>
        exception is IOException or
            UnauthorizedAccessException or
            NotSupportedException or
            System.Security.SecurityException or
            PathTooLongException;

    private void ReportFailure(string jobId, string message)
    {
        SaveFailed?.Invoke(this, $"{message} (задание: {jobId})");
    }
}
