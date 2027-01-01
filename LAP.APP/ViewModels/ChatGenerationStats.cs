using System.Globalization;

namespace LAP.APP.ViewModels;

/// <summary>
/// Статистика потокового ответа по данным llama-server: количество
/// сгенерированных токенов и скорость в токенах в секунду.
/// </summary>
public sealed record ChatGenerationStats(
    int? Tokens,
    double? TokensPerSecond,
    bool IsComplete,
    bool IsReasoning = false)
{
    /// <summary>Короткая строка для чата. Пустая строка — достоверных данных нет.</summary>
    public string Format()
    {
        var parts = new List<string>(2);

        if (TokensPerSecond is double speed && speed > 0)
        {
            string value = speed.ToString("0.0", CultureInfo.InvariantCulture);
            string label = IsComplete
                ? "Средняя скорость"
                : IsReasoning ? "Скорость размышления" : "Скорость";
            parts.Add($"{label}: {value} ток/с");
        }

        if (Tokens is int tokens && tokens > 0)
            parts.Add($"{tokens} ток.");

        return string.Join(" · ", parts);
    }

    public ChatGenerationStats AsComplete() => this with { IsComplete = true, IsReasoning = false };
}
