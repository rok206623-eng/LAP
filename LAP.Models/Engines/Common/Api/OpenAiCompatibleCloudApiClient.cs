using System.IO;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using LAP.Core.Chat;

namespace LAP.Models.Engines.Api;

public sealed class OpenAiCompatibleCloudApiClient : IInferenceApiClient
{
    private readonly HttpClient _httpClient;
    private readonly string _apiKey;
    private readonly Uri _apiRoot;
    private readonly string _modelId;

    public OpenAiCompatibleCloudApiClient(
        HttpClient httpClient,
        string baseUrl,
        string modelId,
        string apiKey)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);
        ArgumentException.ThrowIfNullOrWhiteSpace(apiKey);
        _modelId = modelId.Trim();
        _apiKey = apiKey;
        _apiRoot = NormalizeApiRoot(baseUrl);
    }

    public static Uri NormalizeApiRoot(string baseUrl)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baseUrl);
        string candidate = baseUrl.Trim();
        if (!Uri.TryCreate(candidate, UriKind.Absolute, out Uri? baseUri) ||
            (baseUri.Scheme != Uri.UriSchemeHttps && baseUri.Scheme != Uri.UriSchemeHttp) ||
            !string.IsNullOrEmpty(baseUri.UserInfo) ||
            !string.IsNullOrEmpty(baseUri.Query) ||
            !string.IsNullOrEmpty(baseUri.Fragment))
        {
            throw new ArgumentException("Base URL должен быть абсолютным HTTP(S) URL без учётных данных.", nameof(baseUrl));
        }

        string path = baseUri.AbsolutePath.TrimEnd('/');
        if (!path.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
            path += "/v1";

        var builder = new UriBuilder(baseUri)
        {
            Path = path + "/",
            Query = string.Empty,
            Fragment = string.Empty
        };
        return builder.Uri;
    }

    public Task<IReadOnlyList<string>> GetModelsAsync(
        Uri serverAddress,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(serverAddress);
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<IReadOnlyList<string>>(new[] { _modelId });
    }

    public async Task<string> CompleteAsync(
        Uri serverAddress,
        string model,
        IReadOnlyList<ChatMessage> messages,
        int maxTokens,
        CancellationToken cancellationToken = default)
    {
        ValidateRequest(model, messages, maxTokens);
        using HttpRequestMessage request = CreateRequest(model, messages, maxTokens, stream: false);
        using HttpResponseMessage response = await _httpClient.SendAsync(request, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);

        CompletionResponse? result = await response.Content.ReadFromJsonAsync<CompletionResponse>(cancellationToken: cancellationToken).ConfigureAwait(false);
        string? content = result?.Choices?.FirstOrDefault()?.Message?.Content;
        if (content is null)
            throw new InvalidDataException("API вернул пустой или некорректный ответ.");
        return content;
    }

    public async IAsyncEnumerable<string> CompleteStreamingAsync(
        Uri serverAddress,
        string model,
        IReadOnlyList<ChatMessage> messages,
        int maxTokens,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ValidateRequest(model, messages, maxTokens);
        using HttpRequestMessage request = CreateRequest(model, messages, maxTokens, stream: true);
        using HttpResponseMessage response = await _httpClient.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);

        await using Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var reader = new StreamReader(stream);
        var eventData = new StringBuilder();
        string? finishReason = null;
        bool completed = false;

        while (true)
        {
            string? line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (line is null)
                break;

            if (line.Length == 0)
            {
                foreach (string fragment in ProcessEvent(eventData, ref finishReason, ref completed))
                    yield return fragment;
                continue;
            }

            if (line.StartsWith(':'))
                continue;
            if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                if (eventData.Length > 0)
                    eventData.Append('\n');
                string data = line[5..];
                eventData.Append(data.StartsWith(' ') ? data[1..] : data);
            }
        }

        foreach (string fragment in ProcessEvent(eventData, ref finishReason, ref completed))
            yield return fragment;

        if (!completed)
            throw new InvalidDataException("SSE-поток завершился до маркера [DONE].");
    }

    /// <summary>
    /// Облачный OpenAI-совместимый поток не обязан присылать токены и скорость,
    /// поэтому события содержат только текст: статистика не выдумывается.
    /// </summary>
    public async IAsyncEnumerable<InferenceStreamUpdate> CompleteStreamingWithStatsAsync(
        Uri serverAddress,
        string model,
        IReadOnlyList<ChatMessage> messages,
        int maxTokens,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (string fragment in CompleteStreamingAsync(
                           serverAddress, model, messages, maxTokens, cancellationToken).ConfigureAwait(false))
        {
            yield return new InferenceStreamUpdate(fragment, null);
        }
    }

    private HttpRequestMessage CreateRequest(
        string model,
        IReadOnlyList<ChatMessage> messages,
        int maxTokens,
        bool stream)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, new Uri(_apiRoot, "chat/completions"))
        {
            Content = JsonContent.Create(new CompletionRequest
            {
                Model = model,
                Messages = messages.Select(message => new ApiMessage
                {
                    Role = message.Role switch
                    {
                        ChatRole.System => "system",
                        ChatRole.User => "user",
                        ChatRole.Assistant => "assistant",
                        _ => throw new ArgumentOutOfRangeException(nameof(message.Role), message.Role, "Неподдерживаемая роль сообщения.")
                    },
                    Content = message.Content
                }).ToArray(),
                MaxTokens = maxTokens,
                Stream = stream
            })
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
        return request;
    }

    private static IReadOnlyList<string> ProcessEvent(
        StringBuilder eventData,
        ref string? finishReason,
        ref bool completed)
    {
        if (eventData.Length == 0)
            return Array.Empty<string>();

        string data = eventData.ToString();
        eventData.Clear();
        if (data == "[DONE]")
        {
            if (finishReason is null)
                throw new InvalidDataException("SSE-поток завершился без finish_reason.");
            completed = true;
            if (finishReason == "length")
                throw new GenerationLimitExceededException("Ответ достиг лимита выходных токенов.");
            return Array.Empty<string>();
        }

        using JsonDocument document = JsonDocument.Parse(data);
        JsonElement root = document.RootElement;
        if (!root.TryGetProperty("choices", out JsonElement choices) ||
            choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
            return Array.Empty<string>();

        JsonElement choice = choices[0];
        if (choice.TryGetProperty("finish_reason", out JsonElement reason) && reason.ValueKind == JsonValueKind.String)
        {
            finishReason = reason.GetString();
            if (finishReason is not ("stop" or "length"))
                throw new InvalidDataException("SSE-поток содержит неподдерживаемый finish_reason.");
        }

        if (choice.TryGetProperty("delta", out JsonElement delta) &&
            delta.ValueKind == JsonValueKind.Object &&
            delta.TryGetProperty("content", out JsonElement content) &&
            content.ValueKind == JsonValueKind.String &&
            !string.IsNullOrEmpty(content.GetString()))
            return new[] { content.GetString()! };

        return Array.Empty<string>();
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
            return;

        throw new HttpRequestException(
            $"Ошибка облачного API: HTTP {(int)response.StatusCode} ({SafeReason(response.StatusCode)}).",
            null,
            response.StatusCode);
    }

    private static string SafeReason(System.Net.HttpStatusCode statusCode) => statusCode switch
    {
        System.Net.HttpStatusCode.Unauthorized => "неверный API key или нет доступа",
        System.Net.HttpStatusCode.Forbidden => "доступ запрещён",
        System.Net.HttpStatusCode.NotFound => "endpoint или модель не найдены",
        System.Net.HttpStatusCode.TooManyRequests => "превышен лимит запросов",
        _ when (int)statusCode >= 500 => "ошибка сервера провайдера",
        _ => "запрос отклонён"
    };

    private static void ValidateRequest(string model, IReadOnlyList<ChatMessage> messages, int maxTokens)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        ArgumentNullException.ThrowIfNull(messages);
        if (messages.Count == 0)
            throw new ArgumentException("История сообщений не может быть пустой.", nameof(messages));
        if (maxTokens <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxTokens));
    }

    private sealed class CompletionRequest
    {
        [JsonPropertyName("model")] public required string Model { get; init; }
        [JsonPropertyName("messages")] public required IReadOnlyList<ApiMessage> Messages { get; init; }
        [JsonPropertyName("max_tokens")] public required int MaxTokens { get; init; }
        [JsonPropertyName("stream")] public required bool Stream { get; init; }
    }

    private sealed class ApiMessage
    {
        [JsonPropertyName("role")] public required string Role { get; init; }
        [JsonPropertyName("content")] public required string Content { get; init; }
    }

    private sealed class CompletionResponse
    {
        [JsonPropertyName("choices")] public List<CompletionChoice>? Choices { get; init; }
    }

    private sealed class CompletionChoice
    {
        [JsonPropertyName("message")] public CompletionMessage? Message { get; init; }
    }

    private sealed class CompletionMessage
    {
        [JsonPropertyName("content")] public string? Content { get; init; }
    }
}
