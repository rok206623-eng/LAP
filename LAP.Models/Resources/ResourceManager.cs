namespace LAP.Models.Resources;

/// <summary>Builds a resource plan from the available, best-effort system and model data.</summary>
public sealed class ResourceManager
{
    public const int AutomaticMaxOutputTokens = 2048;
    public const int BalancedMaxOutputTokens = 1024;
    public const int AutomaticFallbackContextSize = 4096;
    public const int BalancedFallbackContextSize = 2048;
    public const int DefaultSafetyMarginTokens = 64;

    private readonly int _safetyMarginTokens;

    public ResourceManager(int safetyMarginTokens = DefaultSafetyMarginTokens)
    {
        if (safetyMarginTokens < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(safetyMarginTokens));
        }

        _safetyMarginTokens = safetyMarginTokens;
    }

    public ResourcePlan CreatePlan(
        ResourceMode mode,
        ResourceSnapshot snapshot,
        ModelResourceInfo model,
        int? manualContextSize = null,
        int? manualGpuLayers = null,
        int? manualMaxTokens = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(model);

        var warnings = new List<string>();
        warnings.AddRange(snapshot.Warnings);
        warnings.AddRange(model.Warnings);
        var assessmentComplete = IsMemoryAssessmentComplete(snapshot, model);
        var confidence = ResourcePlanConfidence.Low;

        if (!assessmentComplete)
        {
            warnings.Add("Оценка памяти неполная: доступные сведения не подтверждают безопасное распределение весов.");
        }
        if (snapshot.GpuAdapters.Count == 0)
        {
            warnings.Add("Сведения об адаптерах GPU недоступны; план не опирается на DXGI как на доступную Vulkan-память.");
        }
        else if (snapshot.GpuAdapters.All(adapter => adapter.LocalMemoryBudgetBytes is null))
        {
            warnings.Add("DXGI-бюджет GPU недоступен; его нельзя использовать как оценку доступной Vulkan-памяти.");
        }
        if (model.ParameterCount is not > 0)
        {
            warnings.Add("Число параметров модели неизвестно; расчёт потребности в памяти невозможен.");
        }
        if (string.IsNullOrWhiteSpace(model.Architecture))
        {
            warnings.Add("Архитектура модели неизвестна; архитектурные формулы не применяются.");
        }
        if (model.ContextLength is not > 0)
        {
            warnings.Add("Заявленный контекст GGUF отсутствует или некорректен; используется ограничение режима.");
        }
        if (snapshot.TotalPhysicalMemoryBytes is not > 0 || snapshot.AvailablePhysicalMemoryBytes is not > 0)
        {
            warnings.Add("Полные сведения об установленной и доступной системной RAM отсутствуют.");
        }
        if (!model.MetadataReadComplete)
        {
            warnings.Add("Чтение метаданных GGUF не завершено; автоматическая оценка ресурсов неполна.");
        }
        warnings.Add("GGUF metadata не содержит распределения весов, квантования и оценки памяти по слоям; безопасное размещение памяти не подтверждено.");

        int contextSize;
        int gpuLayers;
        int maxTokens;

        switch (mode)
        {
            case ResourceMode.Automatic:
                contextSize = SelectAutomaticContext(model, AutomaticFallbackContextSize);
                gpuLayers = -1;
                maxTokens = AutomaticMaxOutputTokens;
                warnings.Add("GPU Layers установлен в -1: фактическое размещение слоёв определяет llama.cpp.");
                break;
            case ResourceMode.Balanced:
                contextSize = SelectAutomaticContext(model, BalancedFallbackContextSize);
                gpuLayers = -1;
                maxTokens = BalancedMaxOutputTokens;
                warnings.Add("GPU Layers установлен в -1: фактическое размещение слоёв определяет llama.cpp.");
                break;
            case ResourceMode.Manual:
                if (manualContextSize is not > 0)
                {
                    throw new ArgumentOutOfRangeException(nameof(manualContextSize), "ContextSize должен быть положительным.");
                }
                if (manualGpuLayers is null or < -1)
                {
                    throw new ArgumentOutOfRangeException(nameof(manualGpuLayers), "GpuLayers должен быть не меньше -1.");
                }
                if (manualMaxTokens is not > 0)
                {
                    throw new ArgumentOutOfRangeException(nameof(manualMaxTokens), "ManualMaxTokens должен быть положительным.");
                }

                contextSize = manualContextSize.Value;
                gpuLayers = manualGpuLayers.Value;
                maxTokens = manualMaxTokens.Value;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(mode));
        }

        if (mode != ResourceMode.Manual && model.ContextLength is > 0 && contextSize > model.ContextLength.Value)
        {
            contextSize = checked((int)model.ContextLength.Value);
        }
        else if (mode == ResourceMode.Manual && model.ContextLength is > 0 && contextSize > model.ContextLength.Value)
        {
            warnings.Add($"Ручной ContextSize ({contextSize}) превышает заявленный контекст модели ({model.ContextLength.Value}); значение сохранено без автоматической корректировки.");
        }

        if (mode == ResourceMode.Manual && model.LayerCount is > 0 && gpuLayers >= 0 && gpuLayers > model.LayerCount.Value)
        {
            warnings.Add($"Ручной GpuLayers ({gpuLayers}) превышает заявленное число слоёв модели ({model.LayerCount.Value}); значение сохранено без корректировки.");
        }

        if ((long)contextSize <= (long)maxTokens + _safetyMarginTokens)
        {
            warnings.Add($"Запуск невозможен: max_tokens ({maxTokens}) + safety margin ({_safetyMarginTokens}) не помещаются в context size ({contextSize}).");
            return new ResourcePlan(
                mode,
                contextSize,
                gpuLayers,
                maxTokens,
                _safetyMarginTokens,
                PromptBudgetTokens: 0,
                CanStart: false,
                IsMemoryAssessmentComplete: assessmentComplete,
                IsGuaranteedSafe: false,
                Confidence: ResourcePlanConfidence.Low,
                Warnings: warnings.AsReadOnly());
        }

        var promptBudget = contextSize - maxTokens - _safetyMarginTokens;
        return new ResourcePlan(
            mode,
            contextSize,
            gpuLayers,
            maxTokens,
            _safetyMarginTokens,
            promptBudget,
            CanStart: true,
            IsMemoryAssessmentComplete: assessmentComplete,
            IsGuaranteedSafe: false,
            Confidence: confidence,
            Warnings: warnings.AsReadOnly());
    }

    private static int SelectAutomaticContext(ModelResourceInfo model, int fallback)
    {
        if (model.ContextLength is not > 0)
        {
            return fallback;
        }

        return Math.Min(fallback, checked((int)Math.Min(model.ContextLength.Value, (uint)int.MaxValue)));
    }

    private static bool IsMemoryAssessmentComplete(ResourceSnapshot snapshot, ModelResourceInfo model)
    {
        // ModelResourceInfo does not currently expose a validated weight distribution,
        // quantization, or per-layer footprint. Present RAM/GPU measurements cannot
        // establish required model memory, and DXGI budget is not Vulkan availability.
        _ = snapshot;
        _ = model;
        return false;
    }
}
