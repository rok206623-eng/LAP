using System.IO;
using System.Net.Http;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using LAP.Models.Music;

namespace LAP.APP.Services;

/// <summary>Параметры локального ace-server, из которых сервис запускает его.</summary>
public sealed record MusicGenerationServerOptions(
    string ExecutablePath,
    string ModelsDirectory,
    int Port,
    string OutputDirectory);

/// <summary>Запрос на генерацию музыки. Значения по умолчанию подходят для turbo-модели.</summary>
public sealed record MusicGenerationServiceRequest(
    string Caption,
    string Lyrics = "",
    bool Instrumental = false,
    double DurationSeconds = 0,
    string Model = "",
    string OutputFormat = "mp3",
    long Seed = -1);

/// <summary>Структурированный результат генерации музыки.</summary>
public sealed record MusicGenerationServiceResult(
    bool Success,
    bool Cancelled,
    string? FilePath,
    string Format,
    string Model,
    double? DurationSeconds,
    string? JobId,
    string? ErrorMessage,
    string? WarningMessage = null);

/// <summary>
/// Генерация музыки через ace-server (acestep.cpp): POST /synth, опрос GET /job,
/// сохранение MP3/WAV в каталог LAP. Не зависит от UI и Agent.
/// </summary>
public sealed class MusicGenerationService : IDisposable
{
    /// <summary>Форматы результата: mp3 и WAV (16/24/32-bit PCM) — штатные форматы движка.</summary>
    public static readonly IReadOnlyList<string> SupportedFormats =
        new[] { "mp3", "wav", "wav16", "wav24", "wav32" };

    private static readonly TimeSpan JobPollInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan JobTimeout = TimeSpan.FromMinutes(15);

    private static readonly JsonSerializerOptions ResultJsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly Func<MusicGenerationServerOptions> _optionsProvider;
    private readonly AceStepServerManager _serverManager = new();
    private readonly HttpClient _httpClient = new() { Timeout = Timeout.InfiniteTimeSpan };
    private bool _disposed;

    public MusicGenerationService(Func<MusicGenerationServerOptions> optionsProvider)
    {
        _optionsProvider = optionsProvider ?? throw new ArgumentNullException(nameof(optionsProvider));
        _serverManager.OutputReceived += (_, line) => OutputReceived?.Invoke(this, line);
        _serverManager.StateChanged += (_, state) => StateChanged?.Invoke(this, state);
    }

    /// <summary>Строки журнала ace-server (выводятся в журнале LAP).</summary>
    public event EventHandler<string>? OutputReceived;

    public event EventHandler<AceStepServerState>? StateChanged;

    public AceStepServerState ServerState => _serverManager.State;

    public Uri? ServerAddress => _serverManager.BaseAddress;

    /// <summary>Сервер был запущен пользователем раньше: LAP им не управляет.</summary>
    public bool UsesExternalServer => _serverManager.IsExternalServer;

    /// <summary>Останавливает только сервер, запущенный самим LAP.</summary>
    public Task StopServerAsync() => _serverManager.StopAsync();

    public async Task<MusicGenerationServiceResult> GenerateAsync(
        MusicGenerationServiceRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        string caption = request.Caption?.Trim() ?? string.Empty;
        string lyrics = request.Lyrics?.Trim() ?? string.Empty;
        string model = request.Model?.Trim() ?? string.Empty;
        string format = NormalizeFormat(request.OutputFormat);

        if (caption.Length == 0)
            return Failure("Не задано описание музыки (caption).", format, model);
        if (caption.Length > 4_000)
            return Failure("Описание музыки слишком длинное (максимум 4000 символов).", format, model);
        if (lyrics.Length > 10_000)
            return Failure("Текст песни слишком длинный (максимум 10000 символов).", format, model);

        double durationSeconds = request.DurationSeconds;
        if (double.IsNaN(durationSeconds) || double.IsInfinity(durationSeconds) ||
            durationSeconds < 0 || durationSeconds > 600 ||
            (durationSeconds > 0 && durationSeconds < 5))
        {
            return Failure("Длительность должна быть от 5 до 600 секунд (0 — автоматически).", format, model);
        }

        if (request.Seed < -1)
            return Failure("Seed должен быть -1 (случайный) или неотрицательным числом.", format, model);

        if (!SupportedFormats.Contains(format, StringComparer.OrdinalIgnoreCase))
            return Failure($"Формат {format} не поддерживается. Используй mp3 или wav.", format, model);

        if (cancellationToken.IsCancellationRequested)
            return new(false, true, null, format, model, null, null, "Генерация музыки отменена.");

        MusicGenerationServerOptions options;
        try
        {
            options = _optionsProvider();
        }
        catch (Exception ex)
        {
            return Failure($"Не удалось прочитать настройки ACE-Step: {ex.Message}", format, model);
        }

        if (string.IsNullOrWhiteSpace(options.ExecutablePath))
            return Failure("Не указан путь к ace-server.exe. Укажи его на вкладке «Медиа-серверы».", format, model);
        if (!File.Exists(options.ExecutablePath))
            return Failure($"Файл ace-server не найден: {options.ExecutablePath}", format, model);
        if (string.IsNullOrWhiteSpace(options.ModelsDirectory))
            return Failure("Не указан каталог GGUF-моделей ACE-Step. Укажи его в настройках движка.", format, model);
        if (!Directory.Exists(options.ModelsDirectory))
            return Failure($"Каталог моделей ACE-Step не найден: {options.ModelsDirectory}", format, model);
        if (options.Port is < 1 or > 65535)
            return Failure($"Некорректный порт ace-server: {options.Port}.", format, model);
        if (string.IsNullOrWhiteSpace(options.OutputDirectory))
            return Failure("Не указан каталог для сохранения музыки.", format, model);

        string outputDirectory;
        try
        {
            outputDirectory = Path.GetFullPath(options.OutputDirectory);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or System.Security.SecurityException)
        {
            return Failure($"Некорректный каталог сохранения музыки: {ex.Message}", format, model);
        }

        AceStepServerStartResult start = await _serverManager
            .StartAsync(options.ExecutablePath, options.ModelsDirectory, options.Port, cancellationToken)
            .ConfigureAwait(false);
        if (!start.Success)
            return Failure(start.ErrorMessage ?? "Не удалось запустить ace-server.", format, model);

        Uri? baseAddress = start.BaseAddress ?? _serverManager.BaseAddress;
        if (baseAddress is null)
            return Failure("ace-server не сообщил адрес HTTP API.", format, model);

        AceStepPropertiesResult props = await _serverManager.GetPropertiesAsync(cancellationToken).ConfigureAwait(false);
        if (!props.Success || props.Properties is null)
            return Failure(props.ErrorMessage ?? "Не удалось получить список моделей ace-server.", format, model);

        AceStepProperties properties = props.Properties;
        string? modelError = ResolveModel(properties, model);
        if (modelError is not null)
            return Failure(modelError, format, model);

        string selectedModel = model.Length > 0 ? model : properties.DitModels[0];
        string effectiveLyrics = ResolveLyrics(lyrics, request.Instrumental);
        if (effectiveLyrics.Length == 0 && properties.LmModels.Count == 0)
        {
            return Failure(
                "Для автоматической генерации текста нужна LM-модель в каталоге ACE-Step. " +
                "Укажи lyrics вручную или запроси инструментальный трек (instrumental).",
                format, model);
        }

        try
        {
            MusicJobOutcome outcome = await GenerateOnServerAsync(
                baseAddress,
                outputDirectory,
                caption,
                effectiveLyrics,
                request.DurationSeconds,
                format,
                selectedModel,
                request.Seed,
                cancellationToken).ConfigureAwait(false);

            string? warning = start.External
                ? "Генерация выполнена на уже запущенном ace-server (процесс запущен не LAP)."
                : null;

            return new(true, false, outcome.FilePath, outcome.Format, selectedModel,
                outcome.DurationSeconds, outcome.JobId, null, warning);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new(false, true, null, format, selectedModel, null, null, "Генерация музыки отменена.");
        }
        catch (Exception ex)
        {
            return Failure($"Ошибка генерации музыки: {ex.Message}", format, selectedModel);
        }
    }

    private async Task<MusicJobOutcome> GenerateOnServerAsync(
        Uri baseAddress,
        string outputDirectory,
        string caption,
        string lyrics,
        double durationSeconds,
        string format,
        string model,
        long seed,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string? jobId = null;

        try
        {
            var payload = new JsonObject
            {
                ["caption"] = caption,
                ["lyrics"] = lyrics,
                ["duration"] = durationSeconds,
                ["output_format"] = format,
                ["synth_model"] = model,
                ["seed"] = seed,
                ["task_type"] = "text2music"
            };

            using var content = new StringContent(
                payload.ToJsonString(ResultJsonOptions),
                System.Text.Encoding.UTF8,
                "application/json");
            using HttpResponseMessage response = await _httpClient
                .PostAsync(new Uri(baseAddress, "/synth"), content, cancellationToken)
                .ConfigureAwait(false);
            string body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                throw new InvalidOperationException(
                    $"ace-server отклонил запрос генерации (HTTP {(int)response.StatusCode}): {DescribeErrorBody(body)}");
            }

            jobId = TryReadJobId(body)
                ?? throw new InvalidOperationException("ace-server не вернул ID задания генерации.");

            string status = await WaitForJobAsync(baseAddress, jobId, cancellationToken).ConfigureAwait(false);
            if (!string.Equals(status, "done", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Задание {jobId} завершилось со статусом «{status}».");

            AceStepAudioPart audio = await DownloadResultAsync(baseAddress, jobId, cancellationToken).ConfigureAwait(false);

            string diskFormat = DetectDiskFormat(audio.ContentType, format);
            string extension = diskFormat.StartsWith("wav", StringComparison.OrdinalIgnoreCase) ? "wav" : "mp3";
            string fileName = $"ace-{DateTime.Now:yyyyMMdd-HHmmss}-{SanitizeFilePart(jobId)}.{extension}";
            string filePath = Path.Combine(outputDirectory, fileName);

            Directory.CreateDirectory(outputDirectory);
            await File.WriteAllBytesAsync(filePath, audio.Data, cancellationToken).ConfigureAwait(false);

            if (!File.Exists(filePath) || new FileInfo(filePath).Length == 0)
                throw new InvalidOperationException($"Аудиофайл не сохранён: {filePath}");

            double? duration = extension == "wav"
                ? AceStepMultipart.TryReadWavDurationSeconds(audio.Data)
                : null;
            if (duration is null && durationSeconds > 0)
                duration = durationSeconds;

            return new MusicJobOutcome(filePath, diskFormat, duration, jobId);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (jobId is not null)
                await TryCancelJobAsync(baseAddress, jobId).ConfigureAwait(false);
            throw;
        }
        catch
        {
            if (jobId is not null)
                await TryCancelJobAsync(baseAddress, jobId).ConfigureAwait(false);
            throw;
        }
    }

    private async Task<string> WaitForJobAsync(
        Uri baseAddress,
        string jobId,
        CancellationToken cancellationToken)
    {
        DateTime deadline = DateTime.UtcNow + JobTimeout;
        Uri statusAddress = new(baseAddress, $"/job?id={Uri.EscapeDataString(jobId)}");

        while (DateTime.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();

            string body;
            using (HttpResponseMessage response = await _httpClient
                .GetAsync(statusAddress, cancellationToken)
                .ConfigureAwait(false))
            {
                body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    throw new InvalidOperationException(
                        $"ace-server не вернул статус задания {jobId} (HTTP {(int)response.StatusCode}): {DescribeErrorBody(body)}");
                }
            }

            string status = TryReadString(body, "status")
                ?? throw new InvalidOperationException($"ace-server вернул статус задания {jobId} в неизвестном формате.");

            if (status is "done" or "failed" or "cancelled")
                return status;

            await Task.Delay(JobPollInterval, cancellationToken).ConfigureAwait(false);
        }

        throw new InvalidOperationException(
            $"ace-server не завершил задание {jobId} за {JobTimeout.TotalMinutes:F0} мин.");
    }

    private async Task<AceStepAudioPart> DownloadResultAsync(
        Uri baseAddress,
        string jobId,
        CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await _httpClient
            .GetAsync(new Uri(baseAddress, $"/job?id={Uri.EscapeDataString(jobId)}&result=1"), cancellationToken)
            .ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            string body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            throw new InvalidOperationException(
                $"ace-server не вернул результат задания {jobId} (HTTP {(int)response.StatusCode}): {DescribeErrorBody(body)}");
        }

        string? contentType = response.Content.Headers.ContentType?.ToString();
        byte[] bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        IReadOnlyList<AceStepAudioPart> parts = AceStepMultipart.Parse(bytes, contentType);

        return AceStepMultipart.PickAudioPart(parts)
            ?? throw new InvalidOperationException($"В ответе задания {jobId} нет аудио.");
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _serverManager.Dispose();
        _httpClient.Dispose();
    }

    private async Task TryCancelJobAsync(Uri baseAddress, string jobId)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using HttpResponseMessage response = await _httpClient
                .PostAsync(new Uri(baseAddress, $"/job?id={Uri.EscapeDataString(jobId)}&cancel=1"), null, timeout.Token)
                .ConfigureAwait(false);
        }
        catch
        {
            // Отмена задания — вспомогательная операция; её ошибка не меняет результат.
        }
    }

    /// <summary>Проверка моделей каталога: DiT для генерации и VAE для декодирования.</summary>
    private static string? ResolveModel(AceStepProperties properties, string model)
    {
        if (properties.DitModels.Count == 0)
        {
            return "В каталоге моделей ACE-Step нет DiT-моделей (acestep-v15-*.gguf). " +
                "Проверь каталог GGUF-моделей в настройках движка.";
        }

        if (properties.VaeModels.Count == 0)
            return "В каталоге моделей ACE-Step нет VAE (vae-*.gguf): декодирование аудио невозможно.";

        if (model.Length == 0)
            return null;

        return properties.DitModels.Contains(model, StringComparer.OrdinalIgnoreCase)
            ? null
            : $"DiT-модель «{model}» не найдена в каталоге ACE-Step. Доступны: {string.Join(", ", properties.DitModels)}.";
    }

    /// <summary>Пустой lyrics и "[Instrumental]" — разные режимы движка.</summary>
    private static string ResolveLyrics(string lyrics, bool instrumental)
    {
        if (lyrics.Length > 0)
            return lyrics;

        return instrumental ? "[Instrumental]" : string.Empty;
    }

    private static string NormalizeFormat(string? format)
    {
        string value = format?.Trim().ToLowerInvariant() ?? string.Empty;
        if (value.Length == 0)
            return "mp3";

        return value is "wav" or "wave" ? "wav16" : value;
    }

    /// <summary>Формат файла по Content-Type ответа; формат запроса — запасной вариант.</summary>
    private static string DetectDiskFormat(string contentType, string requested)
    {
        if (contentType.Contains("mpeg", StringComparison.OrdinalIgnoreCase) ||
            contentType.Contains("mp3", StringComparison.OrdinalIgnoreCase) ||
            contentType.Contains("audio/mp", StringComparison.OrdinalIgnoreCase))
        {
            return "mp3";
        }

        if (contentType.Contains("wav", StringComparison.OrdinalIgnoreCase))
            return requested.StartsWith("wav", StringComparison.OrdinalIgnoreCase) ? requested : "wav16";

        return requested;
    }

    private static string? TryReadJobId(string body) => TryReadString(body, "id");

    private static string? TryReadString(string json, string propertyName)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;

        try
        {
            using JsonDocument document = JsonDocument.Parse(json);
            JsonElement root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object &&
                root.TryGetProperty(propertyName, out JsonElement element) &&
                element.ValueKind == JsonValueKind.String
                    ? element.GetString()
                    : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string SanitizeFilePart(string value)
    {
        string trimmed = value.Length > 32 ? value[..32] : value;
        var builder = new System.Text.StringBuilder(trimmed.Length);
        foreach (char symbol in trimmed)
        {
            if (char.IsLetterOrDigit(symbol) || symbol is '-' or '_')
                builder.Append(symbol);
        }

        return builder.Length == 0 ? "track" : builder.ToString();
    }

    /// <summary>Текст ошибки из тела ответа acestep.cpp: {"error":"..."}.</summary>
    private static string DescribeErrorBody(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
            return "пустой ответ сервера.";

        try
        {
            using JsonDocument document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("error", out JsonElement error) &&
                error.ValueKind == JsonValueKind.String &&
                error.GetString() is { Length: > 0 } message)
            {
                return message;
            }
        }
        catch (JsonException)
        {
        }

        return body.Length > 500 ? body[..500] + "…" : body;
    }

    private static MusicGenerationServiceResult Failure(string message, string format, string model) =>
        new(false, false, null, format, model, null, null, message);

    private sealed record MusicJobOutcome(
        string FilePath,
        string Format,
        double? DurationSeconds,
        string? JobId);
}
