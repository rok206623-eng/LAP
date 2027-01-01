using System.Text.Json;
using System.Text.Json.Serialization;
using LAP.Core.Chat;

namespace LAP.Agent;

/// <summary>Role of an item in the provider-neutral agent conversation.</summary>
public enum AgentMessageRole
{
    System,
    User,
    Assistant,
    Tool
}

/// <summary>Permission action applied to a tool before it can run.</summary>
public enum AgentToolPermission
{
    Deny,
    Allow,
    RequireApproval
}

public enum AgentRunStatus
{
    Completed,
    IterationLimitReached,
    Failed,
    Cancelled
}

/// <summary>Provider-neutral tool metadata. ParametersJsonSchema must be a JSON object.</summary>
public sealed record AgentToolDefinition(
    string Name,
    string Description,
    string ParametersJsonSchema);

/// <summary>A model-requested tool invocation, with arguments encoded as JSON.</summary>
public sealed record AgentToolCall(
    string Id,
    string Name,
    string ArgumentsJson);

/// <summary>A conversation item; tool results use Role=Tool and include ToolCallId.</summary>
public sealed record AgentMessage(
    AgentMessageRole Role,
    string? Content,
    string? Name = null,
    string? ToolCallId = null,
    IReadOnlyList<AgentToolCall>? ToolCalls = null,
    bool? IsSuccess = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? FullContent = null)
{
    /// <summary>Преобразует сообщение Agent в единое сообщение чата.</summary>
    public ChatMessage ToChatMessage() => new(
        Role switch
        {
            AgentMessageRole.System => ChatRole.System,
            AgentMessageRole.User => ChatRole.User,
            _ => ChatRole.Assistant
        },
        Content ?? string.Empty,
        Kind: Role == AgentMessageRole.Tool ? ChatContentKind.ToolResult : ChatContentKind.Text,
        ToolCallId: ToolCallId,
        ToolName: Name,
        ToolFailed: IsSuccess == false);

    /// <summary>Создаёт сообщение Agent из единого сообщения чата.</summary>
    public static AgentMessage FromChatMessage(ChatMessage message)
    {
        AgentMessageRole role = message.Kind == ChatContentKind.ToolResult
            ? AgentMessageRole.Tool
            : message.Role switch
            {
                ChatRole.System => AgentMessageRole.System,
                ChatRole.User => AgentMessageRole.User,
                _ => AgentMessageRole.Assistant
            };

        return new(
            role,
            message.Content,
            message.ToolName,
            message.ToolCallId,
            IsSuccess: message.ToolFailed is { } failed ? !failed : null);
    }
}

/// <summary>Provider-neutral input to a model adapter.</summary>
public sealed record AgentModelRequest(
    IReadOnlyList<AgentMessage> Messages,
    IReadOnlyList<AgentToolDefinition> Tools);

/// <summary>Реальные данные токенизации модели (llama-server timings): токены, время и скорость.</summary>
public sealed record AgentModelTimings(
    int PredictedTokens,
    double PredictedMilliseconds,
    double PredictedPerSecond);

/// <summary>A model response containing text, tool calls, or both.</summary>
public sealed record AgentModelResponse(
    string? Content,
    IReadOnlyList<AgentToolCall>? ToolCalls = null)
{
    /// <summary>Original provider finish_reason, when available (for example stop, tool_calls, or length).</summary>
    public string? FinishReason { get; init; }

    /// <summary>Скорость и число токенов этого ответа, если провайдер их прислал.</summary>
    public AgentModelTimings? Timings { get; init; }
}

/// <summary>
/// Outcome of one tool invocation. Content is the context-safe version returned to the model;
/// FullContent keeps the untrimmed result for the stored history and the chat details.
/// </summary>
public sealed record AgentToolResult(
    string ToolCallId,
    string ToolName,
    bool IsSuccess,
    string Content,
    string? FullContent = null);

public sealed record AgentToolApprovalRequest(
    AgentToolDefinition Tool,
    AgentToolCall Call);

public sealed record AgentOrchestratorOptions
{
    /// <summary>Maximum number of model requests in one run.</summary>
    public int MaxIterations { get; init; } = 1_000;

    /// <summary>Maximum number of tool executions in one run.</summary>
    public int MaxToolCalls { get; init; } = 1_000;
}

public sealed record AgentRunResult(
    AgentRunStatus Status,
    string? FinalAnswer,
    int Iterations,
    IReadOnlyList<AgentMessage> Messages,
    IReadOnlyList<AgentToolResult> ToolResults,
    string? Error = null,
    AgentModelTimings? Timings = null);

/// <summary>Adapter boundary for any model/provider capable of agent responses.</summary>
public interface IAgentModelClient
{
    Task<AgentModelResponse> GenerateAsync(
        AgentModelRequest request,
        CancellationToken cancellationToken = default);
}

/// <summary>A tool implementation owned by the host or a tool-specific assembly.</summary>
public interface IAgentTool
{
    AgentToolDefinition Definition { get; }

    /// <summary>Arguments are guaranteed to be a JSON object; validate tool-specific fields here.</summary>
    Task<string> ExecuteAsync(
        JsonElement arguments,
        CancellationToken cancellationToken = default);
}

public interface IAgentPermissionPolicy
{
    AgentToolPermission GetPermission(string toolName);
}

/// <summary>
/// Optional call-level policy. When the executor's policy implements this interface,
/// it can classify a concrete tool call after its arguments JSON has been parsed.
/// </summary>
public interface IAgentToolCallPermissionPolicy
{
    AgentToolPermission GetPermission(AgentToolDefinition tool, AgentToolCall call);
}

/// <summary>Host callback used when a tool requires explicit user approval.</summary>
public interface IAgentApprovalService
{
    Task<bool> RequestApprovalAsync(
        AgentToolApprovalRequest request,
        CancellationToken cancellationToken = default);
}
