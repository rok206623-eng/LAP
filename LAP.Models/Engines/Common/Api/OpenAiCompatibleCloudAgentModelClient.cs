using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using LAP.Agent;

namespace LAP.Models.Engines.Api;

/// <summary>
/// Non-streaming OpenAI-compatible Cloud adapter for LAP.Agent. This is separate from the
/// ordinary Cloud chat client so its request and response behavior cannot affect that path.
/// </summary>
public sealed class OpenAiCompatibleCloudAgentModelClient : IAgentModelClient
{
    private readonly HttpClient _httpClient;
    private readonly Uri _apiRoot;
    private readonly string _modelId;
    private readonly string _apiKey;
    private readonly int _maxOutputTokens;

    public OpenAiCompatibleCloudAgentModelClient(
        HttpClient httpClient,
        string baseUrl,
        string modelId,
        string apiKey,
        int maxOutputTokens)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);
        ArgumentException.ThrowIfNullOrWhiteSpace(apiKey);
        if (maxOutputTokens <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxOutputTokens));

        _apiRoot = OpenAiCompatibleCloudApiClient.NormalizeApiRoot(baseUrl);
        _modelId = modelId.Trim();
        _apiKey = apiKey;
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

        ApiRequest body = CreateRequestBody(request);
        using var httpRequest = new HttpRequestMessage(
            HttpMethod.Post,
            new Uri(_apiRoot, "chat/completions"))
        {
            Content = JsonContent.Create(body)
        };
        httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);

        using HttpResponseMessage response = await _httpClient.SendAsync(
            httpRequest,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken).ConfigureAwait(false);

        EnsureSuccess(response);

        ApiCompletionResponse? completion;
        try
        {
            completion = await response.Content.ReadFromJsonAsync<ApiCompletionResponse>(
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("Cloud API returned invalid JSON for a Tool Calling response.", exception);
        }

        ApiChoice? choice = completion?.Choices?.FirstOrDefault();
        if (choice?.Message is null)
            throw new InvalidDataException("Cloud API response did not contain choices[0].message.");

        string finishReason = choice.FinishReason
            ?? throw new InvalidDataException("Cloud API response did not contain finish_reason.");
        if (string.IsNullOrWhiteSpace(finishReason))
            throw new InvalidDataException("Cloud API returned an empty finish_reason.");

        IReadOnlyList<AgentToolCall> toolCalls = ParseToolCalls(choice.Message.ToolCalls);
        if (string.Equals(finishReason, "tool_calls", StringComparison.Ordinal))
        {
            if (toolCalls.Count == 0)
                throw new InvalidDataException("Cloud API reported finish_reason='tool_calls' but returned no tool_calls.");
        }
        else if (toolCalls.Count > 0)
        {
            throw new InvalidDataException(
                $"Cloud API returned tool_calls with finish_reason='{finishReason}'. Tool calls were not accepted.");
        }

        if (toolCalls.Count == 0 &&
            !string.Equals(finishReason, "content_filter", StringComparison.Ordinal) &&
            string.IsNullOrWhiteSpace(choice.Message.Content))
        {
            throw new InvalidDataException("Cloud API returned neither assistant text nor tool calls.");
        }

        return new AgentModelResponse(choice.Message.Content, toolCalls)
        {
            FinishReason = finishReason
        };
    }

    private ApiRequest CreateRequestBody(AgentModelRequest request)
    {
        var tools = new List<ApiToolDefinition>(request.Tools.Count);
        var toolNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (AgentToolDefinition tool in request.Tools)
        {
            ArgumentNullException.ThrowIfNull(tool);
            ArgumentException.ThrowIfNullOrWhiteSpace(tool.Name);
            ArgumentException.ThrowIfNullOrWhiteSpace(tool.Description);
            if (!toolNames.Add(tool.Name))
                throw new ArgumentException($"Duplicate tool name '{tool.Name}'.", nameof(request));

            using JsonDocument schema = JsonDocument.Parse(tool.ParametersJsonSchema);
            if (schema.RootElement.ValueKind != JsonValueKind.Object)
                throw new ArgumentException($"Tool '{tool.Name}' parameters schema must be a JSON object.", nameof(request));

            tools.Add(new ApiToolDefinition
            {
                Function = new ApiFunctionDefinition
                {
                    Name = tool.Name,
                    Description = tool.Description,
                    Parameters = schema.RootElement.Clone()
                }
            });
        }

        return new ApiRequest
        {
            Model = _modelId,
            Messages = request.Messages.Select(ToApiMessage).ToArray(),
            MaxTokens = _maxOutputTokens,
            Stream = false,
            Tools = tools.Count == 0 ? null : tools,
            ToolChoice = tools.Count == 0 ? null : "auto"
        };
    }

    private static ApiMessage ToApiMessage(AgentMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        return message.Role switch
        {
            AgentMessageRole.System => CreateTextMessage("system", message),
            AgentMessageRole.User => CreateTextMessage("user", message),
            AgentMessageRole.Assistant => CreateAssistantMessage(message),
            AgentMessageRole.Tool => CreateToolResultMessage(message),
            _ => throw new ArgumentOutOfRangeException(nameof(message.Role), message.Role, "Unknown agent message role.")
        };
    }

    private static ApiMessage CreateTextMessage(string role, AgentMessage message)
    {
        if (message.Content is null)
            throw new ArgumentException($"{role} messages must have content.", nameof(message));
        if (message.ToolCalls is { Count: > 0 })
            throw new ArgumentException($"{role} messages cannot contain tool_calls.", nameof(message));

        return new ApiMessage { Role = role, Content = message.Content };
    }

    private static ApiMessage CreateAssistantMessage(AgentMessage message)
    {
        IReadOnlyList<AgentToolCall>? calls = message.ToolCalls;
        List<ApiRequestToolCall>? apiCalls = null;
        if (calls is { Count: > 0 })
        {
            apiCalls = new List<ApiRequestToolCall>(calls.Count);
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (AgentToolCall call in calls)
            {
                ArgumentNullException.ThrowIfNull(call);
                ArgumentException.ThrowIfNullOrWhiteSpace(call.Id);
                ArgumentException.ThrowIfNullOrWhiteSpace(call.Name);
                if (!ids.Add(call.Id))
                    throw new ArgumentException($"Duplicate tool call id '{call.Id}' in assistant message.", nameof(message));
                ValidateArguments(call.ArgumentsJson, call.Name);

                apiCalls.Add(new ApiRequestToolCall
                {
                    Id = call.Id,
                    Function = new ApiFunctionCall
                    {
                        Name = call.Name,
                        Arguments = call.ArgumentsJson
                    }
                });
            }
        }
        else if (message.ToolCallId is not null)
        {
            throw new ArgumentException("Assistant messages cannot contain tool_call_id.", nameof(message));
        }

        if (message.Content is null && apiCalls is null)
            throw new ArgumentException("Assistant messages must contain content or tool_calls.", nameof(message));

        return new ApiMessage { Role = "assistant", Content = message.Content, ToolCalls = apiCalls };
    }

    private static ApiMessage CreateToolResultMessage(AgentMessage message)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(message.ToolCallId);
        if (message.Content is null)
            throw new ArgumentException("Tool result messages must have content.", nameof(message));
        if (message.ToolCalls is { Count: > 0 })
            throw new ArgumentException("Tool result messages cannot contain tool_calls.", nameof(message));

        return new ApiMessage
        {
            Role = "tool",
            Content = message.Content,
            ToolCallId = message.ToolCallId,
            Name = message.Name
        };
    }

    private static IReadOnlyList<AgentToolCall> ParseToolCalls(List<ApiResponseToolCall>? responseCalls)
    {
        if (responseCalls is null || responseCalls.Count == 0)
            return Array.Empty<AgentToolCall>();

        var calls = new List<AgentToolCall>(responseCalls.Count);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (ApiResponseToolCall? responseCall in responseCalls)
        {
            if (responseCall is null || string.IsNullOrWhiteSpace(responseCall.Id))
                throw new InvalidDataException("Cloud API returned a tool_call without an id.");
            if (!ids.Add(responseCall.Id))
                throw new InvalidDataException($"Cloud API returned duplicate tool_call id '{responseCall.Id}'.");
            if (!string.Equals(responseCall.Type, "function", StringComparison.Ordinal))
                throw new InvalidDataException("Cloud API returned a tool_call with an unsupported type.");

            string name = responseCall.Function?.Name
                ?? throw new InvalidDataException("Cloud API returned a tool_call without function.name.");
            string arguments = responseCall.Function.Arguments
                ?? throw new InvalidDataException("Cloud API returned a tool_call without function.arguments.");
            if (string.IsNullOrWhiteSpace(name))
                throw new InvalidDataException("Cloud API returned an empty tool function name.");
            ValidateArguments(arguments, name);
            calls.Add(new AgentToolCall(responseCall.Id, name, arguments));
        }

        return calls;
    }

    private static void ValidateArguments(string arguments, string toolName)
    {
        ArgumentNullException.ThrowIfNull(arguments);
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

    private static void EnsureSuccess(HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode)
            return;

        int status = (int)response.StatusCode;
        string explanation = status is 400 or 404 or 422
            ? " The provider may not support OpenAI-compatible Tool Calling, or may reject the endpoint, model, or tool schema."
            : string.Empty;
        throw new HttpRequestException(
            $"Cloud Tool Calling request failed with HTTP {status} ({response.ReasonPhrase}).{explanation}",
            null,
            response.StatusCode);
    }

    private sealed class ApiRequest
    {
        [JsonPropertyName("model")]
        public required string Model { get; init; }

        [JsonPropertyName("messages")]
        public required IReadOnlyList<ApiMessage> Messages { get; init; }

        [JsonPropertyName("max_tokens")]
        public required int MaxTokens { get; init; }

        [JsonPropertyName("stream")]
        public required bool Stream { get; init; }

        [JsonPropertyName("tools")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public IReadOnlyList<ApiToolDefinition>? Tools { get; init; }

        [JsonPropertyName("tool_choice")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? ToolChoice { get; init; }
    }

    private sealed class ApiMessage
    {
        [JsonPropertyName("role")]
        public required string Role { get; init; }

        [JsonPropertyName("content")]
        [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
        public string? Content { get; init; }

        [JsonPropertyName("tool_calls")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public IReadOnlyList<ApiRequestToolCall>? ToolCalls { get; init; }

        [JsonPropertyName("tool_call_id")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? ToolCallId { get; init; }

        [JsonPropertyName("name")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Name { get; init; }
    }

    private sealed class ApiToolDefinition
    {
        [JsonPropertyName("type")]
        public string Type { get; init; } = "function";

        [JsonPropertyName("function")]
        public required ApiFunctionDefinition Function { get; init; }
    }

    private sealed class ApiFunctionDefinition
    {
        [JsonPropertyName("name")]
        public required string Name { get; init; }

        [JsonPropertyName("description")]
        public required string Description { get; init; }

        [JsonPropertyName("parameters")]
        public required JsonElement Parameters { get; init; }
    }

    private sealed class ApiRequestToolCall
    {
        [JsonPropertyName("id")]
        public required string Id { get; init; }

        [JsonPropertyName("type")]
        public string Type { get; init; } = "function";

        [JsonPropertyName("function")]
        public required ApiFunctionCall Function { get; init; }
    }

    private sealed class ApiFunctionCall
    {
        [JsonPropertyName("name")]
        public required string Name { get; init; }

        [JsonPropertyName("arguments")]
        public required string Arguments { get; init; }
    }

    private sealed class ApiCompletionResponse
    {
        public ApiCompletionResponse() { }

        [JsonPropertyName("choices")]
        public List<ApiChoice>? Choices { get; init; }
    }

    private sealed class ApiChoice
    {
        public ApiChoice() { }

        [JsonPropertyName("finish_reason")]
        public string? FinishReason { get; init; }

        [JsonPropertyName("message")]
        public ApiResponseMessage? Message { get; init; }
    }

    private sealed class ApiResponseMessage
    {
        public ApiResponseMessage() { }

        [JsonPropertyName("content")]
        public string? Content { get; init; }

        [JsonPropertyName("tool_calls")]
        public List<ApiResponseToolCall>? ToolCalls { get; init; }
    }

    private sealed class ApiResponseToolCall
    {
        public ApiResponseToolCall() { }

        [JsonPropertyName("id")]
        public string? Id { get; init; }

        [JsonPropertyName("type")]
        public string? Type { get; init; }

        [JsonPropertyName("function")]
        public ApiResponseFunctionCall? Function { get; init; }
    }

    private sealed class ApiResponseFunctionCall
    {
        public ApiResponseFunctionCall() { }

        [JsonPropertyName("name")]
        public string? Name { get; init; }

        [JsonPropertyName("arguments")]
        public string? Arguments { get; init; }
    }
}
