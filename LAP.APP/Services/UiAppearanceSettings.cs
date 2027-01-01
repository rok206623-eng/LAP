using System.IO;
using System.Text.Json;

namespace LAP.APP.Services;

/// <summary>
/// Настройки внешнего вида LAP: тема, акцент, масштаб и размер текста чата.
/// Хранятся отдельно от settings.json в %LOCALAPPDATA%\LAP\ui.json.
/// </summary>
public sealed class UiAppearanceSettings
{
    public string Theme { get; set; } = "Dark";

    public string Accent { get; set; } = "Indigo";

    public double Scale { get; set; } = 1.0;

    public double ChatFontSize { get; set; } = 14;

    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "LAP",
        "ui.json");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public static UiAppearanceSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                UiAppearanceSettings? loaded = JsonSerializer.Deserialize<UiAppearanceSettings>(
                    File.ReadAllText(FilePath),
                    JsonOptions);
                if (loaded is not null)
                {
                    loaded.Normalize();
                    return loaded;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // Повреждённый или недоступный файл не мешает запуску: берутся значения по умолчанию.
        }

        return new UiAppearanceSettings();
    }

    public void Save()
    {
        try
        {
            string? directory = Path.GetDirectoryName(FilePath);
            if (!string.IsNullOrWhiteSpace(directory))
                Directory.CreateDirectory(directory);

            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, JsonOptions));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Ошибка записи внешнего вида не показывает диалог и не ломает интерфейс.
        }
    }

    public void Normalize()
    {
        Theme = string.Equals(Theme, "Light", StringComparison.OrdinalIgnoreCase)
            ? "Light"
            : "Dark";

        Accent = Accent is "Indigo" or "Emerald" or "Violet" or "Amber" or "Rose" or "Graphite"
            ? Accent
            : "Indigo";

        if (double.IsNaN(Scale) || Scale < 0.85 || Scale > 1.25)
            Scale = 1.0;
        Scale = Math.Round(Scale, 1);
        if (Scale is not (0.9 or 1.0 or 1.1 or 1.2))
            Scale = 1.0;

        if (double.IsNaN(ChatFontSize) || ChatFontSize < 12 || ChatFontSize > 18)
            ChatFontSize = 14;
        ChatFontSize = Math.Round(ChatFontSize);
    }
}
