using System.Text.Json;
using LAP.Core.Chat;

namespace LAP.Agent;

/// <summary>
/// Agent-элементы одного шага, которых нет в таблице сообщений чата:
/// assistant(tool_calls) и tool-результаты.
/// </summary>
public sealed record AgentHistoryFragment(
    Guid UserMessageId,
    IReadOnlyList<AgentMessage> Messages);

/// <summary>
/// Документ истории Agent. Тексты user/assistant в него не пишутся: они уже есть
/// в сообщениях чата. Хранится только то, что из чата восстановить нельзя.
/// </summary>
public sealed record AgentHistoryDocument(
    int Version,
    IReadOnlyList<AgentHistoryFragment> Fragments)
{
    /// <summary>Версия формата документа. Старый формат — простой список AgentMessage.</summary>
    public const int CurrentVersion = 2;

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true
    };

    /// <summary>
    /// Сериализует только tool-элементы истории. Шаг определяется по сообщению
    /// пользователя из чата: у него тот же текст и есть Id хранения.
    /// </summary>
    public static string CreateJson(
        IReadOnlyList<AgentMessage> history,
        IReadOnlyList<ChatMessage> chatMessages) =>
        JsonSerializer.Serialize(
            new AgentHistoryDocument(CurrentVersion, CollectFragments(history, chatMessages)),
            Options);

    /// <summary>
    /// Группирует tool-элементы истории по Id сообщения пользователя чата.
    /// Обычные ответы assistant в группы не попадают.
    /// </summary>
    public static List<AgentHistoryFragment> CollectFragments(
        IReadOnlyList<AgentMessage> history,
        IReadOnlyList<ChatMessage> chatMessages)
    {
        ArgumentNullException.ThrowIfNull(history);
        ArgumentNullException.ThrowIfNull(chatMessages);

        var persistedUserMessages = chatMessages
            .Where(message => message.Role == ChatRole.User && message.Id is not null)
            .ToArray();

        var fragments = new List<AgentHistoryFragment>();
        int userIndex = 0;
        Guid? currentUserId = null;
        var currentMessages = new List<AgentMessage>();

        foreach (AgentMessage? message in history)
        {
            if (message is null || message.Role == AgentMessageRole.System)
                continue;

            if (message.Role == AgentMessageRole.User)
            {
                FlushFragment(fragments, currentUserId, currentMessages);
                currentUserId = null;
                currentMessages = new List<AgentMessage>();

                // Порядок шагов одинаков в чате и в истории Agent: ищем следующее совпадение.
                while (userIndex < persistedUserMessages.Length)
                {
                    ChatMessage candidate = persistedUserMessages[userIndex++];
                    if (string.Equals(candidate.Content, message.Content ?? string.Empty, StringComparison.Ordinal))
                    {
                        currentUserId = candidate.Id;
                        break;
                    }
                }

                continue;
            }

            // Обычный ответ assistant уже есть в чате — не дублируем его.
            bool isToolStep = message.Role == AgentMessageRole.Tool ||
                (message.Role == AgentMessageRole.Assistant && message.ToolCalls is { Count: > 0 });
            if (isToolStep && currentUserId is not null)
                currentMessages.Add(message);
        }

        FlushFragment(fragments, currentUserId, currentMessages);

        return fragments;
    }

    /// <summary>
    /// Собирает полную последовательность Agent из документа и сообщений чата.
    /// Старый формат (список AgentMessage целиком) читается как раньше.
    /// </summary>
    public static List<AgentMessage> Restore(
        IReadOnlyList<ChatMessage>? chatMessages,
        string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return BuildFromChatMessages(chatMessages);

        using JsonDocument parsed = JsonDocument.Parse(json);

        // Старые записи: полная история в одном списке.
        if (parsed.RootElement.ValueKind == JsonValueKind.Array)
        {
            List<AgentMessage>? legacy = JsonSerializer.Deserialize<List<AgentMessage>>(json, Options);
            return legacy ?? BuildFromChatMessages(chatMessages);
        }

        AgentHistoryDocument? document = JsonSerializer.Deserialize<AgentHistoryDocument>(json, Options);
        if (document?.Fragments is not { Count: > 0 } || chatMessages is null)
            return BuildFromChatMessages(chatMessages);

        var toolSteps = new Dictionary<Guid, IReadOnlyList<AgentMessage>>();
        foreach (AgentHistoryFragment fragment in document.Fragments)
        {
            if (fragment.Messages is { Count: > 0 } && !toolSteps.ContainsKey(fragment.UserMessageId))
                toolSteps[fragment.UserMessageId] = fragment.Messages;
        }

        var history = new List<AgentMessage>();
        foreach (ChatMessage message in chatMessages)
        {
            if (message.Role is not (ChatRole.User or ChatRole.Assistant))
                continue;

            history.Add(AgentMessage.FromChatMessage(message));

            // Tool-шаг стоит сразу после своего сообщения пользователя.
            if (message.Role == ChatRole.User &&
                message.Id is { } userId &&
                toolSteps.TryGetValue(userId, out IReadOnlyList<AgentMessage>? steps))
            {
                history.AddRange(steps);
            }
        }

        return history;
    }

    private static List<AgentMessage> BuildFromChatMessages(IReadOnlyList<ChatMessage>? chatMessages)
    {
        var history = new List<AgentMessage>();
        if (chatMessages is null)
            return history;

        foreach (ChatMessage message in chatMessages)
        {
            if (message.Role is not (ChatRole.User or ChatRole.Assistant))
                continue;

            history.Add(AgentMessage.FromChatMessage(message));
        }

        return history;
    }

    private static void FlushFragment(
        List<AgentHistoryFragment> fragments,
        Guid? userId,
        List<AgentMessage> messages)
    {
        if (userId is { } id && messages.Count > 0)
            fragments.Add(new AgentHistoryFragment(id, messages));
    }
}
