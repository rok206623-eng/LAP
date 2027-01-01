using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using LAP.Agent;

namespace LAP.Models.Engines.Api;

/// <summary>
/// Non-streaming Tool Calling adapter for llama-server's OpenAI-compatible chat-completions API.
/// Tool support still depends on the loaded model and its chat template.
/// </summary>
public sealed class LlamaCppAgentModelClient : IAgentModelClient
{
    private const int MaximumErrorBodyCharacters = 2_000;

    private readonly HttpClient _httpClient;
    private readonly Uri _serverAddress;
    private readonly string _modelId;
    private readonly int _maxOutputTokens;

    public LlamaCppAgentModelClient(
        HttpClient httpClient,
        Uri serverAddress,
        string modelId,
        int maxOutputTokens)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        ArgumentNullException.ThrowIfNull(serverAddress);
        if (!serverAddress.IsAbsoluteUri ||
            (serverAddress.Scheme != Uri.UriSchemeHttp && serverAddress.Scheme != Uri.UriSchemeHttps))
        {
            throw new ArgumentException("Server address must be an absolute HTTP(S) URI.", nameof(serverAddress));
        }
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);
        if (maxOutputTokens <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxOutputTokens));

        _serverAddress = serverAddress;
        _modelId = modelId.Trim();
        _maxOutputTokens = maxOutputTokens;
    }

    public async Task<AgentModelResponse> GenerateAsync(
        AgentModelRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Messages);
        ArgumentNullException.ThrowIfNull(request.Tools);
        cancellationToken.ThrowIfCancellationRequested();

        if (request.Messages.Count == 0)
            throw new ArgumentException("Agent model request must contain at least one message.", nameof(request));

        JsonObject payload = CreatePayload(request);
        using var httpRequest = new HttpRequestMessage(
            HttpMethod.Post,
            new Uri(_serverAddress, "/v1/chat/completions"))
        {
            Content = JsonContent.Create(payload)
        };

        using HttpResponseMessage response = await _httpClient.SendAsync(
            httpRequest,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken).ConfigureAwait(false);

        await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);

        string responseJson = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        using JsonDocument document = ParseResponse(responseJson);
        return ParseCompletion(document.RootElement);
    }

    private JsonObject CreatePayload(AgentModelRequest request)
    {
        var messages = new JsonArray();
        foreach (AgentMessage message in request.Messages)
            messages.Add(ToApiMessage(message));

        var payload = new JsonObject
        {
            ["model"] = _modelId,
            ["messages"] = messages,
            ["max_tokens"] = _maxOutputTokens,
            ["stream"] = false
        };

        if (request.Tools.Count == 0)
            return payload;

        var tools = new JsonArray();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (AgentToolDefinition tool in request.Tools)
        {
            ArgumentNullException.ThrowIfNull(tool);
            ArgumentException.ThrowIfNullOrWhiteSpace(tool.Name);
            ArgumentException.ThrowIfNullOrWhiteSpace(tool.Description);
            if (!names.Add(tool.Name))
                throw new ArgumentException($"Duplicate tool name '{tool.Name}'.", nameof(request));

            JsonNode? schema = JsonNode.Parse(tool.ParametersJsonSchema);
            if (schema is not JsonObject)
                throw new ArgumentException($"Tool '{tool.Name}' parameters schema must be a JSON object.", nameof(request));

            tools.Add(new JsonObject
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

        payload["tools"] = tools;
        payload["tool_choice"] = "auto";
        return payload;
    }

    private static JsonObject ToApiMessage(AgentMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        string role = message.Role switch
        {
            AgentMessageRole.System => "system",
            AgentMessageRole.User => "user",
            AgentMessageRole.Assistant => "assistant",
            AgentMessageRole.Tool => "tool",
            _ => throw new ArgumentOutOfRangeException(nameof(message.Role), message.Role, "Unknown agent message role.")
        };

        var apiMessage = new JsonObject
        {
            ["role"] = role,
            ["content"] = message.Content
        };

        switch (message.Role)
        {
            case AgentMessageRole.System:
            case AgentMessageRole.User:
                if (message.Content is null)
                    throw new ArgumentException($"{role} messages must have content.", nameof(message));
                if (message.ToolCalls is { Count: > 0 } || message.ToolCallId is not null)
                    throw new ArgumentException($"{role} messages cannot contain tool-call fields.", nameof(message));
                break;

            case AgentMessageRole.Assistant:
                if (message.ToolCallId is not null)
                    throw new ArgumentException("Assistant messages cannot contain tool_call_id.", nameof(message));
                if (message.ToolCalls is { Count: > 0 } calls)
                {
                    var apiCalls = new JsonArray();
                    var ids = new HashSet<string>(StringComparer.Ordinal);
                    foreach (AgentToolCall call in calls)
                    {
                        ArgumentNullException.ThrowIfNull(call);
                        ArgumentException.ThrowIfNullOrWhiteSpace(call.Id);
                        ArgumentException.ThrowIfNullOrWhiteSpace(call.Name);
                        if (!ids.Add(call.Id))
                            throw new ArgumentException($"Duplicate tool call id '{call.Id}'.", nameof(message));
                        ValidateArguments(call.ArgumentsJson, call.Name);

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
                else if (message.Content is null)
                {
                    throw new ArgumentException("Assistant messages must contain content or tool_calls.", nameof(message));
                }
                break;

            case AgentMessageRole.Tool:
                ArgumentException.ThrowIfNullOrWhiteSpace(message.ToolCallId);
                if (message.Content is null)
                    throw new ArgumentException("Tool result messages must have content.", nameof(message));
                if (message.ToolCalls is { Count: > 0 })
                    throw new ArgumentException("Tool result messages cannot contain tool_calls.", nameof(message));
                apiMessage["tool_call_id"] = message.ToolCallId;
                if (message.Name is not null)
                    apiMessage["name"] = message.Name;
                break;
        }

        return apiMessage;
    }

    private static JsonDocument ParseResponse(string responseJson)
    {
        try
        {
            return JsonDocument.Parse(responseJson);
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("llama-server returned invalid JSON for a Tool Calling response.", exception);
        }
    }

    private static AgentModelResponse ParseCompletion(JsonElement root)
    {
        if (!root.TryGetProperty("choices", out JsonElement choices) ||
            choices.ValueKind != JsonValueKind.Array ||
            choices.GetArrayLength() == 0)
        {
            throw new InvalidDataException("llama-server response did not contain a non-empty choices array.");
        }

        JsonElement choice = choices[0];
        if (!choice.TryGetProperty("message", out JsonElement message) || message.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("llama-server response did not contain choices[0].message.");

        string finishReason = ReadRequiredString(choice, "finish_reason");
        string? content = ReadOptionalString(message, "content");
        IReadOnlyList<AgentToolCall> toolCalls = ParseToolCalls(message);

        if (string.Equals(finishReason, "tool_calls", StringComparison.Ordinal))
        {
            if (toolCalls.Count == 0)
                throw new InvalidDataException("llama-server reported finish_reason='tool_calls' but returned no tool_calls.");
        }
        else if (toolCalls.Count > 0)
        {
            throw new InvalidDataException(
                $"llama-server returned tool_calls with finish_reason='{finishReason}'. Tool calls were not accepted.");
        }

        if (toolCalls.Count == 0 &&
            !string.Equals(finishReason, "content_filter", StringComparison.Ordinal) &&
            string.IsNullOrWhiteSpace(content))
        {
            // llama-server может вернуть весь сгенерированный текст в reasoning_content,
            // оставив content пустым. Это бывает и при finish_reason=stop, и при обрыве
            // по лимиту токенов (finish_reason=length). Без tool_calls используем
            // непустой reasoning_content как ответ ассистента вместо ошибки протокола.
            string? reasoningContent = ReadReasoningContent(message);
            if (!string.IsNullOrWhiteSpace(reasoningContent))
                content = reasoningContent;
            else
                throw new InvalidDataException("llama-server returned neither assistant text nor tool_calls.");
        }

        InferenceTimings? timings = OpenAiCompatibleApiClient.ReadTimings(root);
        return new AgentModelResponse(content, toolCalls)
        {
            FinishReason = finishReason,
            Timings = timings is null
                ? null
                : new AgentModelTimings(
                    timings.PredictedTokens,
                    timings.PredictedMilliseconds,
                    timings.PredictedPerSecond)
        };
    }

    private static IReadOnlyList<AgentToolCall> ParseToolCalls(JsonElement message)
    {
        if (!message.TryGetProperty("tool_calls", out JsonElement toolCalls) ||
            toolCalls.ValueKind == JsonValueKind.Null)
        {
            return Array.Empty<AgentToolCall>();
        }
        if (toolCalls.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("llama-server returned tool_calls in an invalid format.");

        var result = new List<AgentToolCall>(toolCalls.GetArrayLength());
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (JsonElement toolCall in toolCalls.EnumerateArray())
        {
            if (toolCall.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("llama-server returned a non-object tool_call.");

            string id = ReadRequiredString(toolCall, "id");
            if (!ids.Add(id))
                throw new InvalidDataException($"llama-server returned duplicate tool_call id '{id}'.");
            string type = ReadRequiredString(toolCall, "type");
            if (!string.Equals(type, "function", StringComparison.Ordinal))
                throw new InvalidDataException($"llama-server returned unsupported tool_call type '{type}'.");

            if (!toolCall.TryGetProperty("function", out JsonElement function) || function.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("llama-server returned a tool_call without a function object.");

            string name = ReadRequiredString(function, "name");
            string arguments = ReadRequiredString(function, "arguments");
            ValidateArguments(arguments, name);
            result.Add(new AgentToolCall(id, name, arguments));
        }

        return result;
    }

    private static string ReadRequiredString(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out JsonElement value) ||
            value.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(value.GetString()))
        {
            throw new InvalidDataException($"llama-server response is missing string '{propertyName}'.");
        }

        return value.GetString()!;
    }

    private static string? ReadOptionalString(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out JsonElement value) || value.ValueKind == JsonValueKind.Null)
            return null;
        if (value.ValueKind != JsonValueKind.String)
            throw new InvalidDataException($"llama-server response property '{propertyName}' is not a string.");
        return value.GetString();
    }

    private static string? ReadReasoningContent(JsonElement message)
    {
        if (!message.TryGetProperty("reasoning_content", out JsonElement value) ||
            value.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        return value.GetString();
    }

    private static void ValidateArguments(string arguments, string toolName)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(arguments);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException($"Arguments for tool '{toolName}' must be a JSON object.");
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException($"Arguments for tool '{toolName}' are not valid JSON.", exception);
        }
    }

    private static async Task EnsureSuccessAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
            return;

        string body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (body.Length > MaximumErrorBodyCharacters)
            body = body[..MaximumErrorBodyCharacters] + "…";

        string hint = (int)response.StatusCode is 400 or 422
            ? " The request may be unsupported by this llama-server version, model, or chat template, or the tool schema may be invalid."
            : string.Empty;
        throw new HttpRequestException(
            $"llama-server Tool Calling request failed with HTTP {(int)response.StatusCode} ({response.ReasonPhrase}).{hint} Response: {body}",
            null,
            response.StatusCode);
    }
}
