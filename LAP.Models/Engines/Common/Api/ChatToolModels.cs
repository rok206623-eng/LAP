namespace LAP.Models.Engines.Api;

/// <summary>Описание инструмента для OpenAI-compatible chat completions (llama.cpp tool calling).</summary>
public sealed record ChatToolDefinition(
    string Name,
    string Description,
    string ParametersJsonSchema);

/// <summary>Вызов инструмента, запрошенный моделью в ответе chat completions.</summary>
public sealed record ChatToolCall(
    string Id,
    string Name,
    string ArgumentsJson);

/// <summary>Сообщение запроса chat completions с поддержкой ролей tool/assistant tool_calls.</summary>
public sealed record ChatCompletionMessage(
    string Role,
    string? Content,
    IReadOnlyList<ChatToolCall>? ToolCalls = null,
    string? ToolCallId = null,
    string? Name = null);

/// <summary>Итог одного потокового ответа модели: текст и (или) вызовы инструментов.</summary>
public sealed record ChatCompletionTurn(
    string? Content,
    IReadOnlyList<ChatToolCall> ToolCalls,
    string? FinishReason);
