namespace LAP.Models.Engines.Api;

/// <summary>
/// Реальные данные токенизации llama-server (поле timings): сколько токенов
/// сгенерировано и с какой скоростью. Это не оценка по символам.
/// </summary>
public sealed record InferenceTimings(
    int PredictedTokens,
    double PredictedMilliseconds,
    double PredictedPerSecond);

/// <summary>
/// Событие потокового ответа: текстовый фрагмент и статистика скорости,
/// если сервер её прислал (llama-server с timings_per_token).
/// </summary>
public sealed record InferenceStreamUpdate(
    string? Text = null,
    InferenceTimings? Timings = null,
    string? Reasoning = null);
