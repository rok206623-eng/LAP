namespace LAP.Models.Resources;

public enum ResourceMode
{
    Automatic,
    Balanced,
    Manual
}

public enum ResourcePlanConfidence
{
    Low,
    Medium,
    High
}

/// <summary>A proposed launch configuration and matching prompt/output token budget.</summary>
public sealed record ResourcePlan(
    ResourceMode Mode,
    int ContextSize,
    int GpuLayers,
    int MaxOutputTokens,
    int SafetyMarginTokens,
    int PromptBudgetTokens,
    bool CanStart,
    bool IsMemoryAssessmentComplete,
    bool IsGuaranteedSafe,
    ResourcePlanConfidence Confidence,
    IReadOnlyList<string> Warnings)
{
    public bool HasValidContextBudget => CanStart
        && PromptBudgetTokens >= 0
        && (long)ContextSize == (long)PromptBudgetTokens + MaxOutputTokens + SafetyMarginTokens;
}
