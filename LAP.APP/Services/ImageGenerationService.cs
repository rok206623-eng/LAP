using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using LAP.Models.Images;

namespace LAP.APP.Services;

/// <summary>Параметры локального sd-server, из которых сервис запускает его на время генерации.</summary>
public sealed record ImageGenerationServerOptions(
    string ExecutablePath,
    string ModelsDirectory,
    int Port,
    string OutputDirectory,
    string ModelSpec);

/// <summary>Запрос на генерацию изображения. Значения по умолчанию подходят для большинства моделей.</summary>
public sealed record ImageGenerationServiceRequest(
    string Prompt,
    string NegativePrompt = "",
    int Width = 512,
    int Height = 512,
    int Steps = 20,
    double CfgScale = 7.0,
    long Seed = -1,
    int Count = 1);

/// <summary>Фактические параметры выполненной генерации.</summary>
public sealed record ImageGenerationParameters(
    string Prompt,
    string NegativePrompt,
    int Width,
    int Height,
    int Steps,
    double CfgScale,
    long Seed,
    int Count);

/// <summary>Структурированный результат генерации изображения.</summary>
public sealed record ImageGenerationServiceResult(
    bool Success,
    bool Cancelled,
    IReadOnlyList<string> ImagePaths,
    ImageGenerationParameters Parameters,
    string? ErrorMessage,
    string? WarningMessage = null);

/// <summary>
/// Общий сервис генерации изображений через sd-server (stable-diffusion.cpp).
/// Не зависит от UI, Agent и чата. Жизненный цикл движков выполняет
/// <see cref="LocalModelCoordinator"/>, а опрос задания и сохранение файлов —
/// <see cref="StableDiffusionImageSaveAdapter"/>.
/// </summary>
public sealed class ImageGenerationService : IDisposable
{
    private readonly LocalModelCoordinator _coordinator;
    private readonly Func<ImageGenerationServerOptions> _optionsProvider;
    private readonly HttpClient _httpClient = new() { Timeout = Timeout.InfiniteTimeSpan };
    private readonly StableDiffusionImageSaveAdapter _saveAdapter = new();
    private bool _disposed;

    public ImageGenerationService(
        LocalModelCoordinator coordinator,
        Func<ImageGenerationServerOptions> optionsProvider)
    {
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        _optionsProvider = optionsProvider ?? throw new ArgumentNullException(nameof(optionsProvider));
    }

    public async Task<ImageGenerationServiceResult> GenerateAsync(
        ImageGenerationServiceRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        string prompt = request.Prompt ?? string.Empty;
        if (string.IsNullOrWhiteSpace(prompt))
            return Failure("Не задан prompt для генерации изображения.");
        if (prompt.Length > 8_000)
            return Failure("Prompt слишком длинный (максимум 8000 символов).");

        string negativePrompt = request.NegativePrompt ?? string.Empty;
        if (negativePrompt.Length > 8_000)
            return Failure("Negative prompt слишком длинный (максимум 8000 символов).");

        if (request.Width is < 64 or > 4096 || request.Height is < 64 or > 4096)
            return Failure("Ширина и высота изображения должны быть от 64 до 4096.");
        if (request.Steps is < 1 or > 200)
            return Failure("Число шагов генерации должно быть от 1 до 200.");
        if (double.IsNaN(request.CfgScale) || double.IsInfinity(request.CfgScale) ||
            request.CfgScale is < 0 or > 50)
        {
            return Failure("CFG scale должен быть числом от 0 до 50.");
        }
        if (request.Seed < -1)
            return Failure("Seed должен быть -1 (случайный) или неотрицательным числом.");
        if (request.Count is < 1 or > 32)
            return Failure("Количество изображений должно быть от 1 до 32.");

        var parameters = new ImageGenerationParameters(
            prompt,
            negativePrompt,
            request.Width,
            request.Height,
            request.Steps,
            request.CfgScale,
            request.Seed,
            request.Count);

        if (cancellationToken.IsCancellationRequested)
            return new(false, true, Array.Empty<string>(), parameters, "Генерация изображения отменена.");

        ImageGenerationServerOptions options;
        try
        {
            options = _optionsProvider();
        }
        catch (Exception ex)
        {
            return new(false, false, Array.Empty<string>(), parameters,
                $"Не удалось прочитать настройки sd-server: {ex.Message}");
        }

        if (string.IsNullOrWhiteSpace(options.ExecutablePath))
            return new(false, false, Array.Empty<string>(), parameters,
                "Не указан путь к sd-server.exe. Укажите его на вкладке «Медиа-серверы».");
        if (!File.Exists(options.ExecutablePath))
            return new(false, false, Array.Empty<string>(), parameters,
                $"Файл sd-server не найден: {options.ExecutablePath}");
        if (string.IsNullOrWhiteSpace(options.ModelsDirectory))
            return new(false, false, Array.Empty<string>(), parameters,
                "Не указан каталог моделей sd-server. Укажите его на вкладке «Медиа-серверы».");
        if (!Directory.Exists(options.ModelsDirectory))
            return new(false, false, Array.Empty<string>(), parameters,
                $"Каталог моделей sd-server не найден: {options.ModelsDirectory}");
        if (options.Port is < 1 or > 65535)
            return new(false, false, Array.Empty<string>(), parameters,
                $"Некорректный порт sd-server: {options.Port}.");
        if (string.IsNullOrWhiteSpace(options.ModelSpec))
        {
            // Модель уже загружена в работающий sd-server (её могут выбрать в Web UI):
            // путь к модели из настроек для такой генерации не нужен.
            if (!_coordinator.HasRunningSdServer)
                return new(false, false, Array.Empty<string>(), parameters,
                    "Не выбрана модель stable-diffusion.cpp. Укажите её на вкладке «Медиа-серверы».");
        }
        else
        {
            try
            {
                _ = StableDiffusionCommandLine.ParseModelArguments(options.ModelSpec);
            }
            catch (ArgumentException ex)
            {
                return new(false, false, Array.Empty<string>(), parameters,
                    $"Некорректная модель stable-diffusion.cpp: {ex.Message}");
            }
        }
        if (string.IsNullOrWhiteSpace(options.OutputDirectory))
            return new(false, false, Array.Empty<string>(), parameters,
                "Не указан каталог для сохранения изображений.");

        string outputDirectory;
        try
        {
            outputDirectory = Path.GetFullPath(options.OutputDirectory);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or System.Security.SecurityException)
        {
            return new(false, false, Array.Empty<string>(), parameters,
                $"Некорректный каталог сохранения изображений: {ex.Message}");
        }

        var launchParameters = new SdServerLaunchParameters(
            options.ExecutablePath,
            options.ModelsDirectory,
            options.Port,
            outputDirectory,
            options.ModelSpec.Trim());

        SdServerOperationResult<ImageJobOutcome> operationResult;
        try
        {
            operationResult = await _coordinator.ExecuteWithSdServerAsync(
                launchParameters,
                (baseAddress, token) => GenerateOnServerAsync(
                    baseAddress,
                    outputDirectory,
                    parameters,
                    token),
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new(false, true, Array.Empty<string>(), parameters, "Генерация изображения отменена.");
        }
        catch (Exception ex)
        {
            return new(false, false, Array.Empty<string>(), parameters,
                $"Ошибка генерации изображения: {ex.Message}");
        }

        switch (operationResult.Outcome)
        {
            case SdServerOperationOutcome.Succeeded:
                IReadOnlyList<string> paths = operationResult.Value?.ImagePaths ?? Array.Empty<string>();
                return new(
                    true,
                    false,
                    paths,
                    parameters,
                    null,
                    CombineMessages(operationResult.Value?.WarningMessage, operationResult.ErrorMessage));

            case SdServerOperationOutcome.Cancelled:
                return new(
                    false,
                    true,
                    Array.Empty<string>(),
                    parameters,
                    operationResult.ErrorMessage ?? "Генерация изображения отменена.");

            default:
                return new(
                    false,
                    false,
                    Array.Empty<string>(),
                    parameters,
                    operationResult.ErrorMessage ?? "Не удалось сгенерировать изображение.");
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _saveAdapter.Dispose();
        _httpClient.Dispose();
    }

    private static ImageGenerationServiceResult Failure(string message) =>
        new(false, false, Array.Empty<string>(),
            new ImageGenerationParameters(string.Empty, string.Empty, 0, 0, 0, 0, -1, 0),
            message);

    private static string? CombineMessages(params string?[] messages)
    {
        string[] present = messages
            .Where(message => !string.IsNullOrWhiteSpace(message))
            .Select(message => message!.Trim())
            .ToArray();
        return present.Length == 0 ? null : string.Join(" ", present);
    }

    private async Task<ImageJobOutcome> GenerateOnServerAsync(
        Uri baseAddress,
        string outputDirectory,
        ImageGenerationParameters parameters,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string? jobId = null;

        try
        {
            var payload = new
            {
                prompt = parameters.Prompt,
                negative_prompt = parameters.NegativePrompt,
                width = parameters.Width,
                height = parameters.Height,
                seed = parameters.Seed,
                batch_count = parameters.Count,
                sample_params = new
                {
                    sample_steps = parameters.Steps,
                    guidance = new { txt_cfg = parameters.CfgScale }
                },
                output_format = "png"
            };

            using HttpResponseMessage response = await _httpClient.PostAsJsonAsync(
                new Uri(baseAddress, "/sdcpp/v1/img_gen"),
                payload,
                cancellationToken).ConfigureAwait(false);

            string responseBody = await response.Content
                .ReadAsStringAsync(cancellationToken)
                .ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                throw new InvalidOperationException(
                    $"sd-server отклонил запрос генерации (HTTP {(int)response.StatusCode}): " +
                    DescribeErrorBody(responseBody));
            }

            jobId = StableDiffusionImageSaveAdapter.TryReadJobId(responseBody)
                ?? throw new InvalidOperationException("sd-server не вернул ID задания генерации.");

            StableDiffusionJobSaveResult saveResult = await _saveAdapter.WaitForJobAndSaveAsync(
                jobId,
                baseAddress,
                outputDirectory,
                cancellationToken).ConfigureAwait(false);

            if (saveResult.Cancelled)
            {
                cancellationToken.ThrowIfCancellationRequested();
                throw new InvalidOperationException(
                    saveResult.ErrorMessage ?? $"Задание {jobId} отменено сервером.");
            }

            if (!saveResult.Completed)
            {
                throw new InvalidOperationException(
                    saveResult.ErrorMessage ?? $"Не удалось сохранить результат задания {jobId}.");
            }

            return new ImageJobOutcome(saveResult.ImagePaths, saveResult.ErrorMessage);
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

    private async Task TryCancelJobAsync(Uri baseAddress, string jobId)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var request = new HttpRequestMessage(
                HttpMethod.Post,
                new Uri(baseAddress, "/sdcpp/v1/jobs/" + Uri.EscapeDataString(jobId) + "/cancel"));
            using HttpResponseMessage response = await _httpClient
                .SendAsync(request, timeout.Token)
                .ConfigureAwait(false);
        }
        catch
        {
            // Отмена задания — вспомогательная операция; её ошибка не меняет результат генерации.
        }
    }

    private static string DescribeErrorBody(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
            return "пустой ответ сервера.";

        try
        {
            using JsonDocument document = JsonDocument.Parse(body);
            JsonElement root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("message", out JsonElement message) &&
                    message.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrWhiteSpace(message.GetString()))
                {
                    return message.GetString()!;
                }

                if (root.TryGetProperty("error", out JsonElement error))
                {
                    if (error.ValueKind == JsonValueKind.String &&
                        !string.IsNullOrWhiteSpace(error.GetString()))
                    {
                        return error.GetString()!;
                    }

                    if (error.ValueKind == JsonValueKind.Object &&
                        error.TryGetProperty("message", out JsonElement errorMessage) &&
                        errorMessage.ValueKind == JsonValueKind.String &&
                        !string.IsNullOrWhiteSpace(errorMessage.GetString()))
                    {
                        return errorMessage.GetString()!;
                    }
                }
            }
        }
        catch (JsonException)
        {
        }

        return body.Length > 500 ? body[..500] + "…" : body;
    }

    private sealed record ImageJobOutcome(IReadOnlyList<string> ImagePaths, string? WarningMessage);
}
