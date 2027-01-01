
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using LAP.Context.Tokenization;
using LAP.Core.Chat;

namespace LAP.Models.Engines.Api;

public sealed class LlamaCppTokenCounter : IContextTokenCounter
{
    private readonly HttpClient _httpClient;
    private readonly Uri _serverAddress;

    private static readonly JsonSerializerOptions JsonOptions =
        new(JsonSerializerDefaults.Web);

    public LlamaCppTokenCounter(
        HttpClient httpClient,
        Uri serverAddress)
    {
        _httpClient = httpClient
            ?? throw new ArgumentNullException(nameof(httpClient));

        ArgumentNullException.ThrowIfNull(serverAddress);

        if (!serverAddress.IsAbsoluteUri ||
            (serverAddress.Scheme != Uri.UriSchemeHttp &&
             serverAddress.Scheme != Uri.UriSchemeHttps))
        {
            throw new ArgumentException(
                "Адрес сервера должен быть абсолютным HTTP(S) URL.",
                nameof(serverAddress));
        }

        _serverAddress = serverAddress;
    }

    public async Task<int> CountTokensAsync(
        IReadOnlyList<ChatMessage> messages,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);

        // Шаг 1. Преобразуем сообщения LAP в формат llama.cpp.
        var requestMessages = messages
            .Select(message => new TemplateMessage(
                GetRoleName(message.Role),
                message.Content))
            .ToArray();

        // Шаг 2. Применяем chat template модели.
        var templateRequest = new ApplyTemplateRequest(
            requestMessages);

        using HttpResponseMessage templateResponse =
            await _httpClient.PostAsJsonAsync(
                new Uri(_serverAddress, "/apply-template"),
                templateRequest,
                JsonOptions,
                cancellationToken);

        templateResponse.EnsureSuccessStatusCode();

        ApplyTemplateResponse? templateResult =
            await templateResponse.Content.ReadFromJsonAsync<ApplyTemplateResponse>(
                JsonOptions,
                cancellationToken);

        if (templateResult is null ||
            templateResult.Prompt is null)
        {
            throw new InvalidOperationException(
                "llama.cpp вернул пустой результат применения chat template.");
        }

        // Шаг 3. Подсчитываем токены готового prompt.
        var tokenizeRequest = new TokenizeRequest(
            templateResult.Prompt,
            AddSpecial: false);

        using HttpResponseMessage tokenizeResponse =
            await _httpClient.PostAsJsonAsync(
                new Uri(_serverAddress, "/tokenize"),
                tokenizeRequest,
                JsonOptions,
                cancellationToken);

        tokenizeResponse.EnsureSuccessStatusCode();

        TokenizeResponse? tokenizeResult =
            await tokenizeResponse.Content.ReadFromJsonAsync<TokenizeResponse>(
                JsonOptions,
                cancellationToken);

        if (tokenizeResult?.Tokens is null)
        {
            throw new InvalidOperationException(
                "llama.cpp не вернул массив токенов.");
        }

        return tokenizeResult.Tokens.Length;
    }

    private static string GetRoleName(ChatRole role)
    {
        return role switch
        {
            ChatRole.System => "system",
            ChatRole.User => "user",
            ChatRole.Assistant => "assistant",

            _ => throw new ArgumentOutOfRangeException(
                nameof(role),
                role,
                "Неподдерживаемая роль сообщения.")
        };
    }

    private sealed record TemplateMessage(
        string Role,
        string Content);

    private sealed record ApplyTemplateRequest(
        IReadOnlyList<TemplateMessage> Messages);

    private sealed record ApplyTemplateResponse(
        [property: JsonPropertyName("prompt")]
        string? Prompt);

    private sealed record TokenizeRequest(
        string Content,
        [property: JsonPropertyName("add_special")]
        bool AddSpecial);

    private sealed record TokenizeResponse(
        [property: JsonPropertyName("tokens")]
        int[]? Tokens);
}
