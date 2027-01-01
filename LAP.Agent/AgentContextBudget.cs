using System.Text;
using LAP.Context.Tokenization;
using LAP.Core.Chat;

namespace LAP.Agent;

/// <summary>
/// Token budget for Agent prompts: current model context window minus response reserve
/// and safety margin. Tool definitions are accounted for separately by <see cref="AgentContextLimiter"/>.
/// </summary>
public sealed record AgentContextBudget
{
    public int ContextWindowTokens { get; }
    public int ReservedOutputTokens { get; }
    public int SafetyMarginTokens { get; }

    public int AvailablePromptTokens =>
        ContextWindowTokens - ReservedOutputTokens - SafetyMarginTokens;

    public AgentContextBudget(
        int contextWindowTokens,
        int reservedOutputTokens,
        int safetyMarginTokens = 0)
    {
        if (contextWindowTokens <= 0)
            throw new ArgumentOutOfRangeException(nameof(contextWindowTokens));
        if (reservedOutputTokens < 0)
            throw new ArgumentOutOfRangeException(nameof(reservedOutputTokens));
        if (safetyMarginTokens < 0)
            throw new ArgumentOutOfRangeException(nameof(safetyMarginTokens));
        if ((long)reservedOutputTokens + safetyMarginTokens >= contextWindowTokens)
            throw new ArgumentException(
                "Reserved output tokens and safety margin must leave room for the prompt.");

        ContextWindowTokens = contextWindowTokens;
        ReservedOutputTokens = reservedOutputTokens;
        SafetyMarginTokens = safetyMarginTokens;
    }
}

public sealed record AgentContextLimitResult(
    bool IsWithinBudget,
    IReadOnlyList<AgentMessage> Messages,
    int EstimatedPromptTokens,
    int AvailablePromptTokens,
    int DroppedMessages);

/// <summary>
/// Fits Agent history into the prompt budget using LAP's approximate token counter.
/// Drops oldest completed turns first; System messages and the current turn are protected.
/// </summary>
public sealed class AgentContextLimiter
{
    private readonly ApproximateTokenCounter _tokenCounter = new();
    private readonly AgentContextBudget _budget;

    public AgentContextLimiter(AgentContextBudget budget)
    {
        _budget = budget ?? throw new ArgumentNullException(nameof(budget));
    }

    public AgentContextBudget Budget => _budget;

    /// <summary>
    /// Estimates prompt tokens for the messages and tool definitions using the same
    /// conversion as <see cref="Limit"/>, without trimming the history.
    /// </summary>
    public int EstimatePromptTokens(
        IReadOnlyList<AgentMessage> messages,
        IReadOnlyList<AgentToolDefinition>? tools = null)
    {
        ArgumentNullException.ThrowIfNull(messages);
        tools ??= Array.Empty<AgentToolDefinition>();

        int total = EstimateToolsTokens(tools);
        foreach (AgentMessage message in messages)
            total += EstimateMessageTokens(message);

        return total;
    }

    /// <summary>
    /// Returns the history trimmed to the budget and never splits Assistant(tool_calls)
    /// from their Tool responses (they belong to the same turn).
    /// </summary>
    public AgentContextLimitResult Limit(
        IReadOnlyList<AgentMessage> messages,
        IReadOnlyList<AgentToolDefinition>? tools = null)
    {
        ArgumentNullException.ThrowIfNull(messages);
        tools ??= Array.Empty<AgentToolDefinition>();

        int availablePromptTokens = _budget.AvailablePromptTokens;
        int toolsTokens = EstimateToolsTokens(tools);

        var messageTokens = new int[messages.Count];
        int messageTotal = 0;
        for (int i = 0; i < messages.Count; i++)
        {
            int tokens = EstimateMessageTokens(messages[i]);
            messageTokens[i] = tokens;
            messageTotal += tokens;
        }

        // The current turn (from the last User message to the end) and all System messages
        // are never removed; only completed turns before it are candidates.
        int protectedStart = FindCurrentTurnStart(messages);
        var removableUnits = BuildRemovableUnits(messages, messageTokens, protectedStart);

        var removed = new bool[messages.Count];
        int droppedMessages = 0;

        foreach ((int start, int end, int tokens) in removableUnits)
        {
            if (messageTotal + toolsTokens <= availablePromptTokens)
                break;

            for (int i = start; i < end; i++)
                removed[i] = true;

            messageTotal -= tokens;
            droppedMessages += end - start;
        }

        var keptMessages = new List<AgentMessage>(messages.Count - droppedMessages);
        for (int i = 0; i < messages.Count; i++)
        {
            if (!removed[i])
                keptMessages.Add(messages[i]);
        }

        int estimatedPromptTokens = messageTotal + toolsTokens;
        return new AgentContextLimitResult(
            estimatedPromptTokens <= availablePromptTokens,
            keptMessages,
            estimatedPromptTokens,
            availablePromptTokens,
            droppedMessages);
    }

    private static int FindCurrentTurnStart(IReadOnlyList<AgentMessage> messages)
    {
        for (int i = messages.Count - 1; i >= 0; i--)
        {
            if (messages[i].Role == AgentMessageRole.User)
                return i;
        }

        // History without a user message is treated as fully protected.
        return 0;
    }

    private static List<(int Start, int End, int Tokens)> BuildRemovableUnits(
        IReadOnlyList<AgentMessage> messages,
        int[] messageTokens,
        int protectedStart)
    {
        var units = new List<(int Start, int End, int Tokens)>();
        int index = 0;

        while (index < protectedStart)
        {
            if (messages[index].Role == AgentMessageRole.System)
            {
                index++;
                continue;
            }

            int start = index;
            index++;
            while (index < protectedStart &&
                   messages[index].Role != AgentMessageRole.User &&
                   messages[index].Role != AgentMessageRole.System)
            {
                index++;
            }

            int tokens = 0;
            for (int i = start; i < index; i++)
                tokens += messageTokens[i];

            units.Add((start, index, tokens));
        }

        return units;
    }

    private int EstimateMessageTokens(AgentMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        string text = FlattenMessage(message);
        ChatRole role = message.Role switch
        {
            AgentMessageRole.System => ChatRole.System,
            AgentMessageRole.User => ChatRole.User,
            _ => ChatRole.Assistant
        };

        return _tokenCounter
            .CountTokensAsync(new[] { new ChatMessage(role, text) })
            .GetAwaiter()
            .GetResult();
    }

    private int EstimateToolsTokens(IReadOnlyList<AgentToolDefinition> tools)
    {
        if (tools.Count == 0)
            return 0;

        var builder = new StringBuilder();
        foreach (AgentToolDefinition tool in tools)
        {
            ArgumentNullException.ThrowIfNull(tool);
            builder.Append("tool ").Append(tool.Name).Append(": ").Append(tool.Description).Append('\n');
            builder.Append(tool.ParametersJsonSchema).Append('\n');
        }

        return _tokenCounter
            .CountTokensAsync(new[] { new ChatMessage(ChatRole.System, builder.ToString()) })
            .GetAwaiter()
            .GetResult();
    }

    private static string FlattenMessage(AgentMessage message)
    {
        var builder = new StringBuilder();
        if (message.Content is not null)
            builder.Append(message.Content);

        if (message.ToolCallId is not null || message.Name is not null)
        {
            builder.Append("\n[tool id=")
                .Append(message.ToolCallId)
                .Append(" name=")
                .Append(message.Name)
                .Append(']');
        }

        if (message.ToolCalls is { Count: > 0 } calls)
        {
            foreach (AgentToolCall call in calls)
            {
                if (call is null)
                    continue;

                builder.Append("\n[tool_call id=")
                    .Append(call.Id)
                    .Append(" name=")
                    .Append(call.Name)
                    .Append("] ")
                    .Append(call.ArgumentsJson);
            }
        }

        return builder.ToString();
    }
}
