
using System.Globalization;
using System.IO;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using LAP.Core.Chat;

namespace LAP.Models.Engines.Api;

public sealed class OpenAiCompatibleApiClient : IInferenceApiClient
{
    private readonly HttpClient _httpClient;

    public OpenAiCompatibleApiClient(HttpClient httpClient)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        _httpClient = httpClient;
    }

    public async Task<IReadOnlyList<string>> GetModelsAsync(
        Uri serverAddress,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(serverAddress);

        var requestUri = new Uri(serverAddress, "/v1/models");

        using HttpResponseMessage response = await _httpClient.GetAsync(
            requestUri,
            cancellationToken);

        await EnsureSuccessAsync(response);

        ModelListResponse? result =
            await response.Content.ReadFromJsonAsync<ModelListResponse>(
                cancellationToken);

        return result?.Data?
            .Where(model => !string.IsNullOrWhiteSpace(model.Id))
            .Select(model => model.Id!)
            .ToArray()
            ?? Array.Empty<string>();
    }

    public async Task<string> CompleteAsync(
        Uri serverAddress,
        string model,
        IReadOnlyList<ChatMessage> messages,
        int maxTokens,
        CancellationToken cancellationToken = default)
    {
        ValidateRequest(serverAddress, model, messages, maxTokens);

        ChatCompletionRequest request = CreateRequest(
            model,
            messages,
            maxTokens,
            stream: false);

        var requestUri = new Uri(
            serverAddress,
            "/v1/chat/completions");

        using HttpResponseMessage response =
            await _httpClient.PostAsJsonAsync(
                requestUri,
                request,
                cancellationToken);

        await EnsureSuccessAsync(response);

        ChatCompletionResponse? result =
            await response.Content.ReadFromJsonAsync<ChatCompletionResponse>(
                cancellationToken);

        string? content = result?.Choices?
            .FirstOrDefault()?.Message?.Content;

        if (content is null)
            throw new InvalidOperationException(
                "API вернул пустой или некорректный ответ.");

        return content;
    }

    public async IAsyncEnumerable<string> CompleteStreamingAsync(
        Uri serverAddress,
        string model,
        IReadOnlyList<ChatMessage> messages,
        int maxTokens,
        [EnumeratorCancellation]
        CancellationToken cancellationToken = default)
    {
        await foreach (InferenceStreamUpdate update in CompleteStreamingWithStatsAsync(
                           serverAddress,
                           model,
                           messages,
                           maxTokens,
                           cancellationToken))
        {
            if (!string.IsNullOrEmpty(update.Text))
                yield return update.Text;
        }
    }

    /// <summary>
    /// Потоковый ответ с запросом <c>timings_per_token</c>: llama-server присылает
    /// в каждом событии реальные <c>predicted_n</c> и <c>predicted_per_second</c>.
    /// Текстовый фрагмент и статистика приходят одним событием.
    /// </summary>
    public async IAsyncEnumerable<InferenceStreamUpdate> CompleteStreamingWithStatsAsync(
        Uri serverAddress,
        string model,
        IReadOnlyList<ChatMessage> messages,
        int maxTokens,
        [EnumeratorCancellation]
        CancellationToken cancellationToken = default)
    {
        ValidateRequest(serverAddress, model, messages, maxTokens);

        ChatCompletionRequest request = CreateRequest(
            model,
            messages,
            maxTokens,
            stream: true);
        request.TimingsPerToken = true;

        var requestUri = new Uri(
            serverAddress,
            "/v1/chat/completions");

        using var httpRequest = new HttpRequestMessage(
            HttpMethod.Post,
            requestUri)
        {
            Content = JsonContent.Create(request)
        };

        using HttpResponseMessage response = await _httpClient.SendAsync(
            httpRequest,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);

        await EnsureSuccessAsync(response);

        await using Stream responseStream =
            await response.Content.ReadAsStreamAsync(cancellationToken);

        using var reader = new StreamReader(responseStream);

        var dataBuilder = new StringBuilder();
        string? finishReason = null;

        while (true)
        {
            string? line = await reader.ReadLineAsync(cancellationToken);

            if (line is null)
                break;

            if (line.Length == 0)
            {
                if (dataBuilder.Length > 0)
                {
                    string data = dataBuilder.ToString();
                    dataBuilder.Clear();

                    (bool done, InferenceStreamUpdate update) = HandleStreamEvent(
                        data,
                        ref finishReason);

                    if (done)
                        yield break;

                    if (!string.IsNullOrEmpty(update.Text) ||
                        !string.IsNullOrEmpty(update.Reasoning) ||
                        update.Timings is not null)
                        yield return update;
                }

                continue;
            }

            // SSE-комментарии игнорируются.
            if (line.StartsWith(':'))
                continue;

            if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                if (dataBuilder.Length > 0)
                    dataBuilder.Append('\n');

                string value = line[5..];

                if (value.StartsWith(' '))
                    value = value[1..];

                dataBuilder.Append(value);
            }
        }

        // Обрабатываем последнее событие, если поток завершился
        // без завершающей пустой строки.
        if (dataBuilder.Length > 0)
        {
            string data = dataBuilder.ToString();

            (bool done, InferenceStreamUpdate update) = HandleStreamEvent(
                data,
                ref finishReason);

            if (done)
                yield break;

            if (!string.IsNullOrEmpty(update.Text) ||
                !string.IsNullOrEmpty(update.Reasoning) ||
                update.Timings is not null)
                yield return update;
        }

        if (finishReason == "length")
        {
            throw new GenerationLimitExceededException(
                "llama-server сообщил finish_reason=length, но поток завершился без [DONE]. " +
                "Ответ неполный.");
        }

        throw new InvalidDataException(
            "SSE-поток завершился до подтверждённого маркера [DONE]. Ответ не считается завершённым.");
    }

    /// <summary>
    /// Разбирает одно SSE-событие. done=true — маркер [DONE] (завершение проверено).
    /// </summary>
    private static (bool Done, InferenceStreamUpdate Update) HandleStreamEvent(
        string data,
        ref string? finishReason)
    {
        if (TryParseStreamEvent(
                data,
                out string? content,
                out string? reasoning,
                out string? eventFinishReason,
                out InferenceTimings? timings))
        {
            EnsureValidCompletion(finishReason);
            return (true, new InferenceStreamUpdate(null, timings, reasoning));
        }

        finishReason = UpdateFinishReason(
            finishReason,
            eventFinishReason);

        return (false, new InferenceStreamUpdate(content, timings, reasoning));
    }

    /// <summary>
    /// Потоковый ответ chat completions с поддержкой штатного tool calling llama.cpp.
    /// Текстовые фрагменты передаются в <paramref name="onTextDelta"/> по мере поступления;
    /// вызовы инструментов возвращаются структурированно в <see cref="ChatCompletionTurn.ToolCalls"/>.
    /// Обычный <see cref="CompleteStreamingAsync"/> не изменяется.
    /// </summary>
    public async Task<ChatCompletionTurn> CompleteTurnWithToolsStreamingAsync(
        Uri serverAddress,
        string model,
        IReadOnlyList<ChatCompletionMessage> messages,
        int maxTokens,
        IReadOnlyList<ChatToolDefinition> tools,
        Action<string>? onTextDelta = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(serverAddress);
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(tools);
        if (messages.Count == 0)
            throw new ArgumentException("History messages cannot be empty.", nameof(messages));
        if (maxTokens <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxTokens), "Maximum tokens must be greater than zero.");

        JsonObject payload = CreateToolPayload(model, messages, maxTokens, tools);
        using var httpRequest = new HttpRequestMessage(
            HttpMethod.Post,
            new Uri(serverAddress, "/v1/chat/completions"))
        {
            Content = JsonContent.Create(payload)
        };

        using HttpResponseMessage response = await _httpClient.SendAsync(
            httpRequest,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);

        await EnsureSuccessAsync(response);

        await using Stream responseStream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var reader = new StreamReader(responseStream);

        var contentBuilder = new StringBuilder();
        var toolCallAccumulators = new Dictionary<int, ToolCallAccumulator>();
        var dataBuilder = new StringBuilder();
        string? finishReason = null;
        bool done = false;

        while (true)
        {
            string? line = await reader.ReadLineAsync(cancellationToken);
            if (line is null)
                break;

            if (line.Length == 0)
            {
                if (dataBuilder.Length > 0)
                {
                    string data = dataBuilder.ToString();
                    dataBuilder.Clear();
                    if (HandleToolStreamEvent(
                            data,
                            contentBuilder,
                            toolCallAccumulators,
                            ref finishReason,
                            onTextDelta))
                    {
                        done = true;
                        break;
                    }
                }

                continue;
            }

            if (line.StartsWith(':'))
                continue;

            if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                if (dataBuilder.Length > 0)
                    dataBuilder.Append('\n');
                string value = line[5..];
                if (value.StartsWith(' '))
                    value = value[1..];
                dataBuilder.Append(value);
            }
        }

        if (!done && dataBuilder.Length > 0)
        {
            done = HandleToolStreamEvent(
                dataBuilder.ToString(),
                contentBuilder,
                toolCallAccumulators,
                ref finishReason,
                onTextDelta);
        }

        if (!done)
        {
            if (finishReason == "length")
            {
                throw new GenerationLimitExceededException(
                    "llama-server завершил генерацию с finish_reason=length, но поток завершился без [DONE]. Ответ неполный.");
            }

            throw new InvalidDataException(
                "SSE-поток завершился до подтверждённого маркера [DONE]. Ответ не считается завершённым.");
        }

        if (finishReason is null)
        {
            throw new InvalidDataException(
                "Сервер прислал [DONE], но перед ним не было подтверждённого finish_reason.");
        }

        if (finishReason is not ("stop" or "length" or "tool_calls"))
        {
            throw new InvalidDataException(
                $"SSE-поток содержит неизвестный finish_reason: '{finishReason}'.");
        }

        var toolCalls = new List<ChatToolCall>();
        foreach (KeyValuePair<int, ToolCallAccumulator> pair in toolCallAccumulators.OrderBy(pair => pair.Key))
        {
            ToolCallAccumulator accumulator = pair.Value;
            if (string.IsNullOrWhiteSpace(accumulator.Id))
                throw new InvalidDataException("llama-server вернул tool_call без id.");
            if (string.IsNullOrWhiteSpace(accumulator.Name))
                throw new InvalidDataException("llama-server вернул tool_call без имени функции.");
            string arguments = accumulator.Arguments.Length == 0
                ? "{}"
                : accumulator.Arguments.ToString();
            ValidateToolArguments(arguments, accumulator.Name);
            toolCalls.Add(new ChatToolCall(accumulator.Id!, accumulator.Name, arguments));
        }

        if (finishReason == "tool_calls" && toolCalls.Count == 0)
        {
            throw new InvalidDataException(
                "llama-server сообщил finish_reason=tool_calls, но не вернул tool_calls.");
        }

        if (finishReason == "length" && toolCalls.Count > 0)
        {
            throw new GenerationLimitExceededException(
                "llama-server завершил генерацию с finish_reason=length во время вызова инструмента.");
        }

        if (toolCalls.Count == 0)
        {
            if (finishReason == "length")
            {
                throw new GenerationLimitExceededException(
                    "llama-server завершил генерацию с finish_reason=length. " +
                    "Ответ оборван из-за достижения лимита выходных токенов.");
            }

            if (contentBuilder.Length == 0)
            {
                throw new InvalidDataException("Ответ модели пуст: нет ни текста, ни вызова инструмента.");
            }
        }

        return new ChatCompletionTurn(
            contentBuilder.Length == 0 ? null : contentBuilder.ToString(),
            toolCalls,
            finishReason);
    }

    private static JsonObject CreateToolPayload(
        string model,
        IReadOnlyList<ChatCompletionMessage> messages,
        int maxTokens,
        IReadOnlyList<ChatToolDefinition> tools)
    {
        var apiMessages = new JsonArray();
        foreach (ChatCompletionMessage message in messages)
        {
            ArgumentNullException.ThrowIfNull(message);
            var apiMessage = new JsonObject
            {
                ["role"] = message.Role,
                ["content"] = message.Content is null ? null : JsonValue.Create(message.Content)
            };

            if (message.ToolCalls is { Count: > 0 } calls)
            {
                var apiCalls = new JsonArray();
                foreach (ChatToolCall call in calls)
                {
                    ArgumentNullException.ThrowIfNull(call);
                    apiCalls.Add(new JsonObject
                    {
                        ["id"] = call.Id,
                        ["type"] = "function",
                        ["function"] = new JsonObject
                        {
                            ["name"] = call.Name,
                            ["arguments"] = call.ArgumentsJson
                        }
                    });
                }

                apiMessage["tool_calls"] = apiCalls;
            }

            if (!string.IsNullOrWhiteSpace(message.ToolCallId))
                apiMessage["tool_call_id"] = message.ToolCallId;
            if (!string.IsNullOrWhiteSpace(message.Name))
                apiMessage["name"] = message.Name;

            apiMessages.Add(apiMessage);
        }

        var payload = new JsonObject
        {
            ["model"] = model,
            ["messages"] = apiMessages,
            ["max_tokens"] = maxTokens,
            ["stream"] = true
        };

        if (tools.Count == 0)
            return payload;

        var apiTools = new JsonArray();
        foreach (ChatToolDefinition tool in tools)
        {
            ArgumentNullException.ThrowIfNull(tool);
            ArgumentException.ThrowIfNullOrWhiteSpace(tool.Name);
            ArgumentException.ThrowIfNullOrWhiteSpace(tool.Description);
            JsonNode? schema = JsonNode.Parse(tool.ParametersJsonSchema);
            if (schema is not JsonObject)
                throw new ArgumentException(
                    $"Tool '{tool.Name}' parameters schema must be a JSON object.",
                    nameof(tools));

            apiTools.Add(new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject
                {
                    ["name"] = tool.Name,
                    ["description"] = tool.Description,
                    ["parameters"] = schema
                }
            });
        }

        payload["tools"] = apiTools;
        payload["tool_choice"] = "auto";
        return payload;
    }

    private static bool HandleToolStreamEvent(
        string data,
        StringBuilder contentBuilder,
        Dictionary<int, ToolCallAccumulator> toolCalls,
        ref string? finishReason,
        Action<string>? onTextDelta)
    {
        if (data == "[DONE]")
            return true;

        using JsonDocument document = JsonDocument.Parse(data);
        JsonElement root = document.RootElement;
        if (!root.TryGetProperty("choices", out JsonElement choices) ||
            choices.ValueKind != JsonValueKind.Array ||
            choices.GetArrayLength() == 0)
        {
            return false;
        }

        JsonElement choice = choices[0];
        if (choice.TryGetProperty("finish_reason", out JsonElement finishReasonElement) &&
            finishReasonElement.ValueKind != JsonValueKind.Null)
        {
            if (finishReasonElement.ValueKind != JsonValueKind.String)
                throw new InvalidDataException("SSE-событие содержит finish_reason неверного типа.");

            string? value = finishReasonElement.GetString();
            if (value is not null)
            {
                if (finishReason is not null &&
                    !string.Equals(finishReason, value, StringComparison.Ordinal))
                {
                    throw new InvalidDataException("SSE-поток содержит конфликтующие значения finish_reason.");
                }

                finishReason = value;
            }
        }

        if (!choice.TryGetProperty("delta", out JsonElement delta) ||
            delta.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        if (delta.TryGetProperty("content", out JsonElement contentElement) &&
            contentElement.ValueKind == JsonValueKind.String)
        {
            string? fragment = contentElement.GetString();
            if (!string.IsNullOrEmpty(fragment))
            {
                contentBuilder.Append(fragment);
                onTextDelta?.Invoke(fragment);
            }
        }

        if (delta.TryGetProperty("tool_calls", out JsonElement toolCallsElement) &&
            toolCallsElement.ValueKind == JsonValueKind.Array)
        {
            int position = 0;
            foreach (JsonElement toolCallElement in toolCallsElement.EnumerateArray())
            {
                int index = position;
                if (toolCallElement.ValueKind == JsonValueKind.Object &&
                    toolCallElement.TryGetProperty("index", out JsonElement indexElement))
                {
                    if (indexElement.ValueKind == JsonValueKind.Number && indexElement.TryGetInt32(out int numberIndex))
                        index = numberIndex;
                    else if (indexElement.ValueKind == JsonValueKind.String &&
                             int.TryParse(indexElement.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int textIndex))
                    {
                        index = textIndex;
                    }
                }

                position++;
                if (toolCallElement.ValueKind != JsonValueKind.Object)
                    continue;

                if (!toolCalls.TryGetValue(index, out ToolCallAccumulator? accumulator))
                {
                    accumulator = new ToolCallAccumulator();
                    toolCalls[index] = accumulator;
                }

                if (toolCallElement.TryGetProperty("id", out JsonElement idElement) &&
                    idElement.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrWhiteSpace(idElement.GetString()))
                {
                    accumulator.Id = idElement.GetString();
                }

                if (toolCallElement.TryGetProperty("function", out JsonElement functionElement) &&
                    functionElement.ValueKind == JsonValueKind.Object)
                {
                    if (functionElement.TryGetProperty("name", out JsonElement nameElement) &&
                        nameElement.ValueKind == JsonValueKind.String)
                    {
                        string? name = nameElement.GetString();
                        if (!string.IsNullOrEmpty(name))
                        {
                            if (accumulator.Name.Length == 0)
                                accumulator.Name = name;
                            else if (!accumulator.Name.EndsWith(name, StringComparison.Ordinal))
                                accumulator.Name += name;
                        }
                    }

                    if (functionElement.TryGetProperty("arguments", out JsonElement argumentsElement) &&
                        argumentsElement.ValueKind == JsonValueKind.String)
                    {
                        accumulator.Arguments.Append(argumentsElement.GetString());
                    }
                }
            }
        }

        return false;
    }

    private static void ValidateToolArguments(string arguments, string toolName)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(arguments);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidDataException(
                    $"Arguments for tool '{toolName}' must be a JSON object.");
            }
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException(
                $"Arguments for tool '{toolName}' are not valid JSON.",
                exception);
        }
    }

    private sealed class ToolCallAccumulator
    {
        public string? Id;
        public string Name = string.Empty;
        public readonly StringBuilder Arguments = new();
    }

    private static void ValidateRequest(
        Uri serverAddress,
        string model,
        IReadOnlyList<ChatMessage> messages,
        int maxTokens)
    {
        ArgumentNullException.ThrowIfNull(serverAddress);
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        ArgumentNullException.ThrowIfNull(messages);

        if (messages.Count == 0)
            throw new ArgumentException(
                "История сообщений не может быть пустой.",
                nameof(messages));

        if (maxTokens <= 0)
            throw new ArgumentOutOfRangeException(
                nameof(maxTokens),
                "Максимальное количество токенов должно быть больше нуля.");
    }

    private static ChatCompletionRequest CreateRequest(
        string model,
        IReadOnlyList<ChatMessage> messages,
        int maxTokens,
        bool stream)
    {
        return new ChatCompletionRequest
        {
            Model = model,
            Messages = messages.Select(message => new ApiMessage
            {
                Role = message.Role switch
                {
                    ChatRole.System => "system",
                    ChatRole.User => "user",
                    ChatRole.Assistant => "assistant",
                    _ => throw new ArgumentOutOfRangeException(
                        nameof(message.Role),
                        message.Role,
                        "Неподдерживаемая роль сообщения.")
                },
                Content = message.Content
            }).ToList(),
            MaxTokens = maxTokens,
            Stream = stream ? true : null
        };
    }

    private static bool TryParseStreamEvent(
        string data,
        out string? content,
        out string? reasoning,
        out string? finishReason,
        out InferenceTimings? timings)
    {
        content = null;
        reasoning = null;
        finishReason = null;
        timings = null;

        if (data == "[DONE]")
            return true;

        using JsonDocument document = JsonDocument.Parse(data);

        JsonElement root = document.RootElement;

        timings = ReadTimings(root);

        if (!root.TryGetProperty("choices", out JsonElement choices) ||
            choices.ValueKind != JsonValueKind.Array ||
            choices.GetArrayLength() == 0)
        {
            return false;
        }

        JsonElement choice = choices[0];

        if (choice.TryGetProperty(
                "finish_reason",
                out JsonElement finishReasonElement) &&
            finishReasonElement.ValueKind != JsonValueKind.Null)
        {
            if (finishReasonElement.ValueKind != JsonValueKind.String)
            {
                throw new InvalidDataException(
                    "SSE-событие содержит finish_reason неверного типа.");
            }

            finishReason = finishReasonElement.GetString();
        }

        if (choice.TryGetProperty("delta", out JsonElement delta) &&
            delta.ValueKind == JsonValueKind.Object)
        {
            if (delta.TryGetProperty("content", out JsonElement contentElement) &&
                contentElement.ValueKind == JsonValueKind.String)
            {
                content = contentElement.GetString();
            }

            // Модели с размышлением присылают текст размышления отдельным полем.
            // Он не подменяет ответ, но нужен для живой скорости размышления.
            if (delta.TryGetProperty("reasoning_content", out JsonElement reasoningElement) &&
                reasoningElement.ValueKind == JsonValueKind.String)
            {
                reasoning = reasoningElement.GetString();
            }
            else if (delta.TryGetProperty("reasoning", out JsonElement alternateReasoning) &&
                     alternateReasoning.ValueKind == JsonValueKind.String)
            {
                reasoning = alternateReasoning.GetString();
            }
        }

        return false;
    }

    /// <summary>
    /// Читает поле timings llama-server. Нет данных или они некорректны — null,
    /// чтобы не показывать выдуманную скорость.
    /// </summary>
    internal static InferenceTimings? ReadTimings(JsonElement root)
    {
        if (!root.TryGetProperty("timings", out JsonElement timings) ||
            timings.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (!timings.TryGetProperty("predicted_n", out JsonElement predictedElement) ||
            predictedElement.ValueKind != JsonValueKind.Number ||
            !predictedElement.TryGetInt32(out int predictedTokens) ||
            predictedTokens < 0)
        {
            return null;
        }

        double milliseconds = timings.TryGetProperty("predicted_ms", out JsonElement msElement) &&
            msElement.ValueKind == JsonValueKind.Number && msElement.TryGetDouble(out double ms)
            ? ms
            : 0;

        double perSecond = timings.TryGetProperty("predicted_per_second", out JsonElement speedElement) &&
            speedElement.ValueKind == JsonValueKind.Number && speedElement.TryGetDouble(out double speed)
            ? speed
            : 0;

        if (perSecond <= 0 && predictedTokens > 0 && milliseconds > 0)
            perSecond = predictedTokens * 1000.0 / milliseconds;

        if (predictedTokens == 0 && perSecond <= 0)
            return null;

        return new InferenceTimings(predictedTokens, milliseconds, perSecond);
    }

    private static string? UpdateFinishReason(
        string? currentFinishReason,
        string? eventFinishReason)
    {
        if (eventFinishReason is null)
            return currentFinishReason;

        if (eventFinishReason is not ("stop" or "length"))
        {
            throw new InvalidDataException(
                $"SSE-поток содержит неизвестный finish_reason: '{eventFinishReason}'.");
        }

        if (currentFinishReason is not null &&
            !string.Equals(
                currentFinishReason,
                eventFinishReason,
                StringComparison.Ordinal))
        {
            throw new InvalidDataException(
                "SSE-поток содержит конфликтующие значения finish_reason.");
        }

        return eventFinishReason;
    }

    private static void EnsureValidCompletion(string? finishReason)
    {
        switch (finishReason)
        {
            case "stop":
                return;

            case "length":
                throw new GenerationLimitExceededException(
                    "llama-server завершил генерацию с finish_reason=length. " +
                    "Ответ оборван из-за достижения лимита выходных токенов.");

            case null:
                throw new InvalidDataException(
                    "Сервер прислал [DONE], но перед ним не было подтверждённого finish_reason.");

            default:
                throw new InvalidDataException(
                    $"Невозможно подтвердить завершение потока: '{finishReason}'.");
        }
    }

    private static async Task EnsureSuccessAsync(
        HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode)
            return;

        string errorBody = await response.Content.ReadAsStringAsync();

        throw new HttpRequestException(
            $"Ошибка API: {(int)response.StatusCode} " +
            $"{response.ReasonPhrase}. Ответ: {errorBody}",
            null,
            response.StatusCode);
    }

    private sealed class ModelListResponse
    {
        [JsonPropertyName("data")]
        public List<ModelInfo>? Data { get; set; }
    }

    private sealed class ModelInfo
    {
        [JsonPropertyName("id")]
        public string? Id { get; set; }
    }

    private sealed class ChatCompletionRequest
    {
        [JsonPropertyName("model")]
        public required string Model { get; set; }

        [JsonPropertyName("messages")]
        public required List<ApiMessage> Messages { get; set; }

        [JsonPropertyName("max_tokens")]
        public required int MaxTokens { get; set; }

        [JsonPropertyName("stream")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public bool? Stream { get; set; }

        // llama-server: скорость и число токенов в каждом потоковом событии.
        [JsonPropertyName("timings_per_token")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public bool? TimingsPerToken { get; set; }
    }

    private sealed class ApiMessage
    {
        [JsonPropertyName("role")]
        public required string Role { get; set; }

        [JsonPropertyName("content")]
        public required string Content { get; set; }
    }

    private sealed class ChatCompletionResponse
    {
        [JsonPropertyName("choices")]
        public List<ChatChoice>? Choices { get; set; }
    }

    private sealed class ChatChoice
    {
        [JsonPropertyName("message")]
        public ApiMessage? Message { get; set; }
    }
}

public sealed class GenerationLimitExceededException : InvalidOperationException
{
    public GenerationLimitExceededException(string message)
        : base(message)
    {
    }
}
