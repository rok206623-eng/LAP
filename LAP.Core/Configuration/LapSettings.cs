namespace LAP.Core.Configuration;

public sealed class LapSettings
{
    public string DataDirectory { get; set; } =
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "LAP",
            "Data"
        );

    public string ModelsDirectory { get; set; } =
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "LAP",
            "Models"
        );

    public string LlamaServerExecutablePath { get; set; } = string.Empty;

    public string StableDiffusionExecutablePath { get; set; } = string.Empty;

    /// <summary>
    /// Путь к sd-server.exe (сервер stable-diffusion.cpp со встроенным Web UI).
    /// Это отдельная настройка: sd-cli.exe для встроенного Web UI не подходит.
    /// </summary>
    public string StableDiffusionServerExecutablePath { get; set; } = string.Empty;

    /// <summary>
    /// Порт локального sd-server (прослушивание только 127.0.0.1).
    /// </summary>
    public int StableDiffusionServerPort { get; set; } = 1234;

    /// <summary>
    /// Модель stable-diffusion.cpp: один файл чекпоинта или параметры компонентов
    /// (--diffusion-model, --clip_l, --clip_g, --t5xxl, --llm, --vae и т.п.).
    /// </summary>
    public string StableDiffusionModelPath { get; set; } = string.Empty;

    public string StableDiffusionModelsDirectory { get; set; } = string.Empty;

    public string ImageOutputDirectory { get; set; } = string.Empty;

    /// <summary>
    /// Путь к ace-server.exe (acestep.cpp) — HTTP-сервер генерации музыки.
    /// </summary>
    public string AceStepExecutablePath { get; set; } = string.Empty;

    /// <summary>
    /// Каталог GGUF-моделей ACE-Step (DiT, VAE, LM, embedding). Передаётся
    /// ace-server как --models.
    /// </summary>
    public string AceStepModelsDirectory { get; set; } = string.Empty;

    /// <summary>
    /// Порт локального ace-server (прослушивание только 127.0.0.1).
    /// Не 8080: там обычно работает llama-server.
    /// </summary>
    public int AceStepPort { get; set; } = 8085;

    /// <summary>Каталог сохранения сгенерированной музыки.</summary>
    public string MusicOutputDirectory { get; set; } = string.Empty;

    public string SelectedModelPath { get; set; } = string.Empty;

    /// <summary>
    /// Дополнительные аргументы запуска llama-server, введённые пользователем
    /// (многострочный текст, по одному или несколько аргументов через пробел).
    /// </summary>
    public string AdditionalArguments { get; set; } = string.Empty;

    public string Host { get; set; } = "127.0.0.1";

    public int Port { get; set; } = 8080;

    public int ContextSize { get; set; } = 4096;

    public int GpuLayers { get; set; } = -1;

    public string ResourceMode { get; set; } = "Automatic";

    public int ManualMaxTokens { get; set; } = 2048;

    public string ConnectionMode { get; set; } = "Local";

    /// <summary>
    /// Останавливать другой локальный сервер при запуске: llama-server и sd-server
    /// работают по очереди. Если выключено, серверы могут работать одновременно.
    /// </summary>
    public bool StopOtherServerOnStart { get; set; } = true;

    public string CloudBaseUrl { get; set; } = string.Empty;

    public string CloudModelId { get; set; } = string.Empty;

    public int CloudContextWindowTokens { get; set; } = 8192;

    public int CloudMaxOutputTokens { get; set; } = 2048;

    public int CloudSafetyMarginTokens { get; set; } = 128;

    /// <summary>
    /// Адрес Web UI llama.cpp. Пустая строка — использовать http://{Host}:{Port}/.
    /// </summary>
    public string LlamaWebUiUrl { get; set; } = string.Empty;

    /// <summary>
    /// Разрешённые для Agent директории. Первая (Workspace) — основная рабочая папка;
    /// остальные используются как дополнительные разрешённые каталоги.
    /// </summary>
    public List<string> AgentAllowedDirectories { get; set; } = new();

    /// <summary>
    /// Авторазрешение действий Agent: запрос подтверждения не показывается.
    /// Запреты правил безопасности при этом сохраняются.
    /// </summary>
    public bool AgentAutoApproveAll { get; set; } = false;

    /// <summary>
    /// Доступ Agent в интернет: инструменты WebFetch и WebSearch.
    /// </summary>
    public bool AgentInternetAccessEnabled { get; set; } = true;

    /// <summary>
    /// Расширенные инструменты Agent (ApplyPatch, MultiEdit, Grep, Glob, TodoWrite, TodoRead, AskUser).
    /// </summary>
    public bool AgentExtendedToolsEnabled { get; set; } = true;

    /// <summary>
    /// Дополнительные команды PowerShell, которые Agent выполняет без подтверждения
    /// (через запятую). Запрещённые правилами безопасности команды и пути вне
    /// разрешённых папок всё равно блокируются.
    /// </summary>
    public string AgentExtraPowerShellCommands { get; set; } = string.Empty;

    /// <summary>
    /// Тестовое управление ПК: мышь, клавиатура, запуск программ и скриншоты.
    /// По умолчанию выключено; действия требуют подтверждения, если не включено авторазрешение.
    /// </summary>
    public bool AgentComputerControlEnabled { get; set; } = false;
}
