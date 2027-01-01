
using LAP.Context.Budget;
using LAP.Context.Preparation;
using LAP.Context.Tokenization;
using LAP.Core.Chat;

namespace LAP.Context.Management;

public sealed class ContextManager
{
    private readonly IContextTokenCounter _tokenCounter;

    public ContextManager(IContextTokenCounter tokenCounter)
    {
        _tokenCounter = tokenCounter
            ?? throw new ArgumentNullException(nameof(tokenCounter));
    }


    public async Task<ContextPreparationResult> PrepareAsync(
        IReadOnlyList<ChatMessage> messages,
        ContextBudget budget,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(budget);

        if (messages.Count == 0)
        {
            return new ContextPreparationResult(
                true,
                messages,
                0,
                budget.AvailablePromptTokens,
                0,
                0,
                null);
        }

        int tokenCountCalls = 0;

        // Шаг 1. Проверяем всю историю.
        int promptTokens = await _tokenCounter.CountTokensAsync(
            messages,
            cancellationToken);

        tokenCountCalls++;

        if (promptTokens <= budget.AvailablePromptTokens)
        {
            return new ContextPreparationResult(
                true,
                messages,
                promptTokens,
                budget.AvailablePromptTokens,
                0,
                tokenCountCalls,
                null);
        }

        // Шаг 2. Определяем обязательную часть истории.
        int tailStart = FindTailStart(messages);

        List<(int Start, int End)> turns = SplitIntoTurns(
            messages,
            tailStart);

        // Если удалять нечего, история не помещается.
        if (turns.Count == 0)
        {
            return new ContextPreparationResult(
                false,
                messages,
                promptTokens,
                budget.AvailablePromptTokens,
                0,
                tokenCountCalls,
                "История превышает бюджет контекста. Удаляемых ходов нет.");
        }

        // Шаг 3. Проверяем историю без старых ходов.
        List<ChatMessage> bestMessages = BuildCandidateMessages(
            messages,
            tailStart,
            turns,
            0);

        int bestTokenCount = await _tokenCounter.CountTokensAsync(
            bestMessages,
            cancellationToken);

        tokenCountCalls++;

        if (bestTokenCount > budget.AvailablePromptTokens)
        {
            return new ContextPreparationResult(
                false,
                bestMessages,
                bestTokenCount,
                budget.AvailablePromptTokens,
                messages.Count - bestMessages.Count,
                tokenCountCalls,
                "Даже обязательная часть истории превышает бюджет контекста.");
        }

        // Шаг 4. Ограниченный бинарный поиск.
        int low = 0;
        int high = turns.Count;

        while (high - low > 1 && tokenCountCalls < 5)
        {
            int middle = low + (high - low) / 2;

            List<ChatMessage> candidateMessages =
                BuildCandidateMessages(
                    messages,
                    tailStart,
                    turns,
                    middle);

            int candidateTokens = await _tokenCounter.CountTokensAsync(
                candidateMessages,
                cancellationToken);

            tokenCountCalls++;

            if (candidateTokens <= budget.AvailablePromptTokens)
            {
                low = middle;
                bestMessages = candidateMessages;
                bestTokenCount = candidateTokens;
            }
            else
            {
                high = middle;
            }
        }

        // Шаг 5. Возвращаем лучший проверенный вариант.
        return new ContextPreparationResult(
            true,
            bestMessages,
            bestTokenCount,
            budget.AvailablePromptTokens,
            messages.Count - bestMessages.Count,
            tokenCountCalls,
            null);
    }

    private static int FindTailStart(
    IReadOnlyList<ChatMessage> messages)
    {
        for (int i = messages.Count - 1; i >= 0; i--)
        {
            if (messages[i].Role == ChatRole.User)
                return i;
        }

        for (int i = messages.Count - 1; i >= 0; i--)
        {
            if (messages[i].Role != ChatRole.System)
                return i;
        }

        return 0;
    }

    private static List<(int Start, int End)> SplitIntoTurns(
        IReadOnlyList<ChatMessage> messages,
        int tailStart)
    {
        var turns = new List<(int Start, int End)>();

        int turnStart = -1;
        int firstNonSystemIndex = -1;

        for (int i = 0; i < tailStart; i++)
        {
            if (messages[i].Role == ChatRole.System)
                continue;

            if (messages[i].Role == ChatRole.User)
            {
                if (turnStart >= 0)
                {
                    turns.Add((turnStart, i));
                }
                else if (firstNonSystemIndex >= 0)
                {
                    turns.Add((firstNonSystemIndex, i));
                }

                turnStart = i;
                firstNonSystemIndex = -1;
            }
            else if (firstNonSystemIndex < 0 && turnStart < 0)
            {
                firstNonSystemIndex = i;
            }
        }

        if (turnStart >= 0)
        {
            turns.Add((turnStart, tailStart));
        }
        else if (firstNonSystemIndex >= 0)
        {
            turns.Add((firstNonSystemIndex, tailStart));
        }

        return turns;
    }


    private static List<ChatMessage> BuildCandidateMessages(
        IReadOnlyList<ChatMessage> messages,
        int tailStart,
        List<(int Start, int End)> turns,
        int turnsToKeep)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(turns);

        if (tailStart < 0 || tailStart > messages.Count)
            throw new ArgumentOutOfRangeException(nameof(tailStart));

        if (turnsToKeep < 0 || turnsToKeep > turns.Count)
            throw new ArgumentOutOfRangeException(nameof(turnsToKeep));

        int firstKeptTurnIndex = turns.Count - turnsToKeep;

        var result = new List<ChatMessage>(messages.Count);
        int turnIndex = 0;

        for (int i = 0; i < messages.Count; i++)
        {
            ChatMessage message = messages[i];

            if (message.Role == ChatRole.System || i >= tailStart)
            {
                result.Add(message);
                continue;
            }

            while (turnIndex < firstKeptTurnIndex &&
                   i >= turns[turnIndex].End)
            {
                turnIndex++;
            }

            bool shouldDrop =
                turnIndex < firstKeptTurnIndex &&
                i >= turns[turnIndex].Start &&
                i < turns[turnIndex].End;

            if (!shouldDrop)
                result.Add(message);
        }

        return result;
    }

}
