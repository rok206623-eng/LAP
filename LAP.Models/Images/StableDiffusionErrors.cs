namespace LAP.Models.Images;

/// <summary>
/// Преобразует технический текст ошибки stable-diffusion.cpp в понятное
/// сообщение для пользователя. Полный технический текст пишется в лог.
/// </summary>
public static class StableDiffusionErrors
{
    public static string ToUserMessage(string? engineError)
    {
        if (string.IsNullOrWhiteSpace(engineError))
        {
            return "Ошибка генерации.";
        }

        if (engineError.Contains("identify model family", StringComparison.OrdinalIgnoreCase) ||
            engineError.Contains("read model family", StringComparison.OrdinalIgnoreCase))
        {
            return "Файл основной модели не подходит для stable-diffusion.cpp: движок не смог определить семейство модели. " +
                   "Проверь основной файл: для Qwen-Image-Edit это --diffusion-model, а Qwen2.5-VL указывается через --llm. " +
                   "Техническая причина записана в лог LAP.";
        }

        return engineError;
    }
}
