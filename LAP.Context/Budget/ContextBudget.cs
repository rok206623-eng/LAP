
namespace LAP.Context.Budget;

public sealed record ContextBudget
{
    public int ContextWindowTokens { get; }

    public int ReservedOutputTokens { get; }

    public int SafetyMarginTokens { get; }

    public int AvailablePromptTokens =>
        ContextWindowTokens -
        ReservedOutputTokens -
        SafetyMarginTokens;

    public ContextBudget(
        int contextWindowTokens,
        int reservedOutputTokens,
        int safetyMarginTokens = 0)
    {
        if (contextWindowTokens <= 0)
            throw new ArgumentOutOfRangeException(
                nameof(contextWindowTokens));

        if (reservedOutputTokens < 0)
            throw new ArgumentOutOfRangeException(
                nameof(reservedOutputTokens));

        if (safetyMarginTokens < 0)
            throw new ArgumentOutOfRangeException(
                nameof(safetyMarginTokens));

        if (reservedOutputTokens + safetyMarginTokens >=
            contextWindowTokens)
        {
            throw new ArgumentException(
                "Резерв и запас не могут занимать всё контекстное окно.");
        }

        ContextWindowTokens = contextWindowTokens;
        ReservedOutputTokens = reservedOutputTokens;
        SafetyMarginTokens = safetyMarginTokens;
    }
}
