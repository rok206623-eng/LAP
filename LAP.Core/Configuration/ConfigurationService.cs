using System.Text.Json;

namespace LAP.Core.Configuration;

public sealed class ConfigurationService
{
    private readonly string _settingsPath;

    private readonly JsonSerializerOptions _jsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public ConfigurationService(string? settingsPath = null)
    {
        _settingsPath = settingsPath ??
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "LAP",
                "settings.json"
            );
    }

    public async Task<LapSettings> LoadAsync(
        CancellationToken cancellationToken = default)
    {
        LapSettings defaults = new();
        LapSettings? loadedSettings = null;
        bool shouldSave = false;

        try
        {
            if (File.Exists(_settingsPath))
            {
                string json = await File.ReadAllTextAsync(
                    _settingsPath,
                    cancellationToken);

                loadedSettings = DeserializeSettingsIndependently(
                    json,
                    defaults,
                    out bool resourceFieldsCorrected);
                shouldSave |= resourceFieldsCorrected;
            }
            else
            {
                shouldSave = true;
            }
        }
        catch (JsonException)
        {
            shouldSave = true;
        }
        catch (IOException)
        {
            shouldSave = true;
        }
        catch (UnauthorizedAccessException)
        {
            shouldSave = true;
        }
        catch (System.Security.SecurityException)
        {
            shouldSave = true;
        }

        LapSettings settings = Normalize(
            loadedSettings ?? defaults,
            defaults,
            out bool wasCorrected);

        shouldSave |= wasCorrected || loadedSettings is null;

        if (shouldSave)
        {
            try
            {
                await SaveAsync(settings, cancellationToken);
            }
            catch (IOException)
            {
                // Настройки по умолчанию остаются пригодны в памяти,
                // даже если файл нельзя создать или заменить.
            }
            catch (UnauthorizedAccessException)
            {
                // Не блокируем запуск приложения из-за недоступного файла настроек.
            }
            catch (System.Security.SecurityException)
            {
                // Не блокируем запуск приложения из-за ограничений доступа.
            }
        }

        return settings;
    }

    public async Task SaveAsync(
        LapSettings settings,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);

        string? directory = Path.GetDirectoryName(_settingsPath);

        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        string json = JsonSerializer.Serialize(settings, _jsonOptions);

        string temporaryPath = _settingsPath + ".tmp";

        await File.WriteAllTextAsync(
            temporaryPath,
            json,
            cancellationToken
        );

        File.Move(temporaryPath, _settingsPath, overwrite: true);
    }

    private static LapSettings Normalize(
        LapSettings settings,
        LapSettings defaults,
        out bool wasCorrected)
    {
        string dataDirectory = NormalizeDirectory(
            settings.DataDirectory,
            defaults.DataDirectory);
        string modelsDirectory = NormalizeDirectory(
            settings.ModelsDirectory,
            defaults.ModelsDirectory);
        string executablePath = NormalizeExistingFile(
            settings.LlamaServerExecutablePath,
            defaults.LlamaServerExecutablePath);
        string selectedModelPath = NormalizeExistingFile(
            settings.SelectedModelPath,
            defaults.SelectedModelPath,
            requireGguf: true);
        string additionalArguments = settings.AdditionalArguments ?? string.Empty;
        string host = NormalizeHost(settings.Host, defaults.Host);
        int port = settings.Port is >= 1 and <= 65535
            ? settings.Port
            : defaults.Port;
        int contextSize = settings.ContextSize > 0
            ? settings.ContextSize
            : defaults.ContextSize;
        int gpuLayers = settings.GpuLayers >= -1
            ? settings.GpuLayers
            : defaults.GpuLayers;
        string resourceMode = settings.ResourceMode is "Automatic" or "Balanced" or "Manual"
            ? settings.ResourceMode
            : defaults.ResourceMode;
        int manualMaxTokens = settings.ManualMaxTokens > 0
            ? settings.ManualMaxTokens
            : defaults.ManualMaxTokens;
        string connectionMode = settings.ConnectionMode is "Local" or "Cloud"
            ? settings.ConnectionMode
            : defaults.ConnectionMode;
        string cloudBaseUrl = NormalizeCloudBaseUrl(settings.CloudBaseUrl);
        string cloudModelId = settings.CloudModelId?.Trim() ?? string.Empty;
        int cloudContextWindowTokens = settings.CloudContextWindowTokens > 0
            ? settings.CloudContextWindowTokens
            : defaults.CloudContextWindowTokens;
        int cloudMaxOutputTokens = settings.CloudMaxOutputTokens > 0
            ? settings.CloudMaxOutputTokens
            : defaults.CloudMaxOutputTokens;
        int cloudSafetyMarginTokens = settings.CloudSafetyMarginTokens >= 0
            ? settings.CloudSafetyMarginTokens
            : defaults.CloudSafetyMarginTokens;
        string llamaWebUiUrl = NormalizeLlamaWebUiUrl(settings.LlamaWebUiUrl);
        List<string> agentAllowedDirectories = NormalizeDirectoryList(settings.AgentAllowedDirectories);
        string agentExtraPowerShellCommands = NormalizeAgentExtraCommands(settings.AgentExtraPowerShellCommands);

        string stableDiffusionExecutablePath = NormalizeExistingFile(
            settings.StableDiffusionExecutablePath,
            defaults.StableDiffusionExecutablePath);
        string stableDiffusionServerExecutablePath = NormalizeExistingFile(
            settings.StableDiffusionServerExecutablePath,
            defaults.StableDiffusionServerExecutablePath);
        int stableDiffusionServerPort = settings.StableDiffusionServerPort is >= 1 and <= 65535
            ? settings.StableDiffusionServerPort
            : defaults.StableDiffusionServerPort;
        string stableDiffusionModelPath = settings.StableDiffusionModelPath?.Trim() ?? string.Empty;
        string stableDiffusionModelsDirectory = NormalizeDirectory(
            settings.StableDiffusionModelsDirectory,
            defaults.StableDiffusionModelsDirectory);
        string imageOutputDirectory = NormalizeOutputDirectory(
            settings.ImageOutputDirectory,
            Path.Combine(defaults.DataDirectory, "Images"));
        string aceStepExecutablePath = NormalizeExistingFile(
            settings.AceStepExecutablePath,
            defaults.AceStepExecutablePath);
        string aceStepModelsDirectory = NormalizeDirectory(
            settings.AceStepModelsDirectory,
            defaults.AceStepModelsDirectory);
        int aceStepPort = settings.AceStepPort is >= 1 and <= 65535
            ? settings.AceStepPort
            : defaults.AceStepPort;
        string musicOutputDirectory = NormalizeOutputDirectory(
            settings.MusicOutputDirectory,
            Path.Combine(defaults.DataDirectory, "Music"));

        if ((long)cloudMaxOutputTokens + cloudSafetyMarginTokens >= cloudContextWindowTokens)
        {
            cloudContextWindowTokens = defaults.CloudContextWindowTokens;
            cloudMaxOutputTokens = defaults.CloudMaxOutputTokens;
            cloudSafetyMarginTokens = defaults.CloudSafetyMarginTokens;
        }

        wasCorrected =
            !string.Equals(dataDirectory, settings.DataDirectory, StringComparison.Ordinal) ||
            !string.Equals(modelsDirectory, settings.ModelsDirectory, StringComparison.Ordinal) ||
            !string.Equals(executablePath, settings.LlamaServerExecutablePath, StringComparison.Ordinal) ||
            !string.Equals(selectedModelPath, settings.SelectedModelPath, StringComparison.Ordinal) ||
            !string.Equals(additionalArguments, settings.AdditionalArguments, StringComparison.Ordinal) ||
            !string.Equals(host, settings.Host, StringComparison.Ordinal) ||
            port != settings.Port ||
            contextSize != settings.ContextSize ||
            gpuLayers != settings.GpuLayers ||
            !string.Equals(resourceMode, settings.ResourceMode, StringComparison.Ordinal) ||
            manualMaxTokens != settings.ManualMaxTokens ||
            !string.Equals(connectionMode, settings.ConnectionMode, StringComparison.Ordinal) ||
            !string.Equals(cloudBaseUrl, settings.CloudBaseUrl, StringComparison.Ordinal) ||
            !string.Equals(cloudModelId, settings.CloudModelId, StringComparison.Ordinal) ||
            cloudContextWindowTokens != settings.CloudContextWindowTokens ||
            cloudMaxOutputTokens != settings.CloudMaxOutputTokens ||
            cloudSafetyMarginTokens != settings.CloudSafetyMarginTokens ||
            !string.Equals(llamaWebUiUrl, settings.LlamaWebUiUrl, StringComparison.Ordinal) ||
            !agentAllowedDirectories.SequenceEqual(
                settings.AgentAllowedDirectories ?? new List<string>(),
                StringComparer.Ordinal) ||
            !string.Equals(agentExtraPowerShellCommands, settings.AgentExtraPowerShellCommands ?? string.Empty, StringComparison.Ordinal) ||
            !string.Equals(stableDiffusionExecutablePath, settings.StableDiffusionExecutablePath, StringComparison.Ordinal) ||
            !string.Equals(stableDiffusionServerExecutablePath, settings.StableDiffusionServerExecutablePath, StringComparison.Ordinal) ||
            stableDiffusionServerPort != settings.StableDiffusionServerPort ||
            !string.Equals(stableDiffusionModelPath, settings.StableDiffusionModelPath ?? string.Empty, StringComparison.Ordinal) ||
            !string.Equals(stableDiffusionModelsDirectory, settings.StableDiffusionModelsDirectory, StringComparison.Ordinal) ||
            !string.Equals(imageOutputDirectory, settings.ImageOutputDirectory, StringComparison.Ordinal) ||
            !string.Equals(aceStepExecutablePath, settings.AceStepExecutablePath, StringComparison.Ordinal) ||
            !string.Equals(aceStepModelsDirectory, settings.AceStepModelsDirectory, StringComparison.Ordinal) ||
            aceStepPort != settings.AceStepPort ||
            !string.Equals(musicOutputDirectory, settings.MusicOutputDirectory, StringComparison.Ordinal);

        return new LapSettings
        {
            DataDirectory = dataDirectory,
            ModelsDirectory = modelsDirectory,
            LlamaServerExecutablePath = executablePath,
            SelectedModelPath = selectedModelPath,
            AdditionalArguments = additionalArguments,
            Host = host,
            Port = port,
            ContextSize = contextSize,
            GpuLayers = gpuLayers,
            ResourceMode = resourceMode,
            ManualMaxTokens = manualMaxTokens,
            ConnectionMode = connectionMode,
            StopOtherServerOnStart = settings.StopOtherServerOnStart,
            CloudBaseUrl = cloudBaseUrl,
            CloudModelId = cloudModelId,
            CloudContextWindowTokens = cloudContextWindowTokens,
            CloudMaxOutputTokens = cloudMaxOutputTokens,
            CloudSafetyMarginTokens = cloudSafetyMarginTokens,
            LlamaWebUiUrl = llamaWebUiUrl,
            AgentAllowedDirectories = agentAllowedDirectories,
            AgentAutoApproveAll = settings.AgentAutoApproveAll,
            AgentInternetAccessEnabled = settings.AgentInternetAccessEnabled,
            AgentExtendedToolsEnabled = settings.AgentExtendedToolsEnabled,
            AgentExtraPowerShellCommands = agentExtraPowerShellCommands,
            AgentComputerControlEnabled = settings.AgentComputerControlEnabled,
            StableDiffusionExecutablePath = stableDiffusionExecutablePath,
            StableDiffusionServerExecutablePath = stableDiffusionServerExecutablePath,
            StableDiffusionServerPort = stableDiffusionServerPort,
            StableDiffusionModelPath = stableDiffusionModelPath,
            StableDiffusionModelsDirectory = stableDiffusionModelsDirectory,
            ImageOutputDirectory = imageOutputDirectory,
            AceStepExecutablePath = aceStepExecutablePath,
            AceStepModelsDirectory = aceStepModelsDirectory,
            AceStepPort = aceStepPort,
            MusicOutputDirectory = musicOutputDirectory
        };
    }

    private LapSettings DeserializeSettingsIndependently(
        string json,
        LapSettings defaults,
        out bool wasCorrected)
    {
        wasCorrected = false;
        using JsonDocument document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            wasCorrected = true;
            return defaults;
        }

        LapSettings settings = new();
        foreach (JsonProperty property in document.RootElement.EnumerateObject())
        {
            string propertyName = property.Name;
            JsonElement value = property.Value;
            switch (propertyName.ToUpperInvariant())
            {
                case "DATADIRECTORY":
                    settings.DataDirectory = ReadString(value, defaults.DataDirectory, ref wasCorrected);
                    break;
                case "MODELSDIRECTORY":
                    settings.ModelsDirectory = ReadString(value, defaults.ModelsDirectory, ref wasCorrected);
                    break;
                case "LLAMASERVEREXECUTABLEPATH":
                    settings.LlamaServerExecutablePath = ReadString(value, defaults.LlamaServerExecutablePath, ref wasCorrected);
                    break;
                case "SELECTEDMODELPATH":
                    settings.SelectedModelPath = ReadString(value, defaults.SelectedModelPath, ref wasCorrected);
                    break;
                case "ADDITIONALARGUMENTS":
                    settings.AdditionalArguments = ReadString(value, defaults.AdditionalArguments, ref wasCorrected);
                    break;
                case "HOST":
                    settings.Host = ReadString(value, defaults.Host, ref wasCorrected);
                    break;
                case "PORT":
                    settings.Port = ReadInt32(value, defaults.Port, ref wasCorrected);
                    break;
                case "CONTEXTSIZE":
                    settings.ContextSize = ReadInt32(value, defaults.ContextSize, ref wasCorrected);
                    break;
                case "GPULAYERS":
                    settings.GpuLayers = ReadInt32(value, defaults.GpuLayers, ref wasCorrected);
                    break;
                case "RESOURCEMODE":
                    settings.ResourceMode = ReadString(value, defaults.ResourceMode, ref wasCorrected);
                    break;
                case "MANUALMAXTOKENS":
                    settings.ManualMaxTokens = ReadInt32(value, defaults.ManualMaxTokens, ref wasCorrected);
                    break;
                case "CONNECTIONMODE":
                    settings.ConnectionMode = ReadString(value, defaults.ConnectionMode, ref wasCorrected);
                    break;
                case "STOPOTHERSERVERONSTART":
                    settings.StopOtherServerOnStart = ReadBoolean(value, defaults.StopOtherServerOnStart, ref wasCorrected);
                    break;
                case "CLOUDBASEURL":
                    settings.CloudBaseUrl = ReadString(value, defaults.CloudBaseUrl, ref wasCorrected);
                    break;
                case "CLOUDMODELID":
                    settings.CloudModelId = ReadString(value, defaults.CloudModelId, ref wasCorrected);
                    break;
                case "CLOUDCONTEXTWINDOWTOKENS":
                    settings.CloudContextWindowTokens = ReadInt32(value, defaults.CloudContextWindowTokens, ref wasCorrected);
                    break;
                case "CLOUDMAXOUTPUTTOKENS":
                    settings.CloudMaxOutputTokens = ReadInt32(value, defaults.CloudMaxOutputTokens, ref wasCorrected);
                    break;
                case "CLOUDSAFETYMARGINTOKENS":
                    settings.CloudSafetyMarginTokens = ReadInt32(value, defaults.CloudSafetyMarginTokens, ref wasCorrected);
                    break;
                case "LLAMAWEBUIURL":
                    settings.LlamaWebUiUrl = ReadString(value, defaults.LlamaWebUiUrl, ref wasCorrected);
                    break;
                case "AGENTALLOWEDDIRECTORIES":
                    settings.AgentAllowedDirectories = ReadStringList(value, ref wasCorrected);
                    break;
                case "AGENTAUTOAPPROVEALL":
                    settings.AgentAutoApproveAll = ReadBoolean(value, defaults.AgentAutoApproveAll, ref wasCorrected);
                    break;
                case "AGENTINTERNETACCESSENABLED":
                    settings.AgentInternetAccessEnabled = ReadBoolean(value, defaults.AgentInternetAccessEnabled, ref wasCorrected);
                    break;
                case "AGENTEXTENDEDTOOLSENABLED":
                    settings.AgentExtendedToolsEnabled = ReadBoolean(value, defaults.AgentExtendedToolsEnabled, ref wasCorrected);
                    break;
                case "AGENTEXTRAPOWERSHELLCOMMANDS":
                    settings.AgentExtraPowerShellCommands = ReadString(value, defaults.AgentExtraPowerShellCommands, ref wasCorrected);
                    break;
                case "AGENTCOMPUTERCONTROLENABLED":
                    settings.AgentComputerControlEnabled = ReadBoolean(value, defaults.AgentComputerControlEnabled, ref wasCorrected);
                    break;
                case "STABLEDIFFUSIONEXECUTABLEPATH":
                    settings.StableDiffusionExecutablePath = ReadString(value, defaults.StableDiffusionExecutablePath, ref wasCorrected);
                    break;
                case "STABLEDIFFUSIONSERVEREXECUTABLEPATH":
                    settings.StableDiffusionServerExecutablePath = ReadString(value, defaults.StableDiffusionServerExecutablePath, ref wasCorrected);
                    break;
                case "STABLEDIFFUSIONSERVERPORT":
                    settings.StableDiffusionServerPort = ReadInt32(value, defaults.StableDiffusionServerPort, ref wasCorrected);
                    break;
                case "STABLEDIFFUSIONMODELPATH":
                    settings.StableDiffusionModelPath = ReadString(value, defaults.StableDiffusionModelPath, ref wasCorrected);
                    break;
                case "STABLEDIFFUSIONMODELSDIRECTORY":
                    settings.StableDiffusionModelsDirectory = ReadString(value, defaults.StableDiffusionModelsDirectory, ref wasCorrected);
                    break;
                case "IMAGEOUTPUTDIRECTORY":
                    settings.ImageOutputDirectory = ReadString(value, defaults.ImageOutputDirectory, ref wasCorrected);
                    break;
                case "ACESTEPEXECUTABLEPATH":
                    settings.AceStepExecutablePath = ReadString(value, defaults.AceStepExecutablePath, ref wasCorrected);
                    break;
                case "ACESTEPMODELSDIRECTORY":
                    settings.AceStepModelsDirectory = ReadString(value, defaults.AceStepModelsDirectory, ref wasCorrected);
                    break;
                case "ACESTEPPORT":
                    settings.AceStepPort = ReadInt32(value, defaults.AceStepPort, ref wasCorrected);
                    break;
                case "MUSICOUTPUTDIRECTORY":
                    settings.MusicOutputDirectory = ReadString(value, defaults.MusicOutputDirectory, ref wasCorrected);
                    break;
            }
        }

        return settings;
    }

    private static string ReadString(
        JsonElement value,
        string fallback,
        ref bool wasCorrected)
    {
        if (value.ValueKind == JsonValueKind.String && value.GetString() is { } text)
        {
            return text;
        }

        wasCorrected = true;
        return fallback;
    }

    private static List<string> ReadStringList(JsonElement value, ref bool wasCorrected)
    {
        if (value.ValueKind != JsonValueKind.Array)
        {
            wasCorrected = true;
            return new List<string>();
        }

        var result = new List<string>();
        foreach (JsonElement item in value.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && item.GetString() is { } text)
            {
                result.Add(text);
            }
            else
            {
                wasCorrected = true;
            }
        }

        return result;
    }

    /// <summary>Список дополнительных команд PowerShell: простые имена через запятую, без дублей.</summary>
    private static string NormalizeAgentExtraCommands(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;

        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string raw in value.Split(new[] { ',', ';', '\n', '\r', '\t' }, StringSplitOptions.RemoveEmptyEntries))
        {
            string token = raw.Trim();
            if (token.Length is 0 or > 64)
                continue;
            if (!token.All(character => char.IsLetterOrDigit(character) || character is '-' or '_' or '.'))
                continue;
            if (seen.Add(token))
                result.Add(token);
            if (result.Count >= 64)
                break;
        }

        return string.Join(", ", result);
    }

    private static List<string> NormalizeDirectoryList(IEnumerable<string>? directories)
    {
        var normalized = new List<string>();
        if (directories is null)
            return normalized;

        var seen = new HashSet<string>(OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal);

        foreach (string? raw in directories)
        {
            if (string.IsNullOrWhiteSpace(raw))
                continue;

            try
            {
                string fullPath = Path.TrimEndingDirectorySeparator(
                    Path.GetFullPath(raw.Trim()));

                if (!Directory.Exists(fullPath))
                    continue;

                FileAttributes attributes = File.GetAttributes(fullPath);
                if ((attributes & FileAttributes.Directory) == 0 ||
                    (attributes & FileAttributes.ReparsePoint) != 0)
                {
                    continue;
                }

                if (seen.Add(fullPath))
                    normalized.Add(fullPath);
            }
            catch (Exception ex) when (
                IsInvalidPathException(ex) ||
                ex is IOException or UnauthorizedAccessException)
            {
                // Некорректные или недоступные пути не попадают в настройки.
            }
        }

        return normalized;
    }

    private static bool ReadBoolean(
        JsonElement value,
        bool fallback,
        ref bool wasCorrected)
    {
        if (value.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            return value.GetBoolean();
        }

        wasCorrected = true;
        return fallback;
    }

    private static int ReadInt32(
        JsonElement value,
        int fallback,
        ref bool wasCorrected)
    {
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int number))
        {
            return number;
        }

        wasCorrected = true;
        return fallback;
    }

    /// <summary>
    /// Каталог результата генерации: папка может ещё не существовать — её создаст
    /// сервис генерации. Некорректный путь заменяется запасным.
    /// </summary>
    private static string NormalizeOutputDirectory(
        string? path,
        string fallback)
    {
        if (string.IsNullOrWhiteSpace(path))
            return fallback;

        try
        {
            string fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path.Trim()));
            if (!Directory.Exists(fullPath) && File.Exists(fullPath))
                return fallback;

            return fullPath;
        }
        catch (Exception ex) when (IsInvalidPathException(ex))
        {
            return fallback;
        }
    }

    private static string NormalizeDirectory(
        string? path,
        string fallback)
    {
        if (string.IsNullOrWhiteSpace(path))
            return fallback;

        try
        {
            return Directory.Exists(path)
                ? Path.GetFullPath(path)
                : fallback;
        }
        catch (Exception ex) when (IsInvalidPathException(ex))
        {
            return fallback;
        }
    }

    private static string NormalizeExistingFile(
        string? path,
        string fallback,
        bool requireGguf = false)
    {
        if (string.IsNullOrWhiteSpace(path))
            return fallback;

        try
        {
            if (!File.Exists(path) ||
                (requireGguf && !string.Equals(
                    Path.GetExtension(path),
                    ".gguf",
                    StringComparison.OrdinalIgnoreCase)))
            {
                return fallback;
            }

            return Path.GetFullPath(path);
        }
        catch (Exception ex) when (IsInvalidPathException(ex))
        {
            return fallback;
        }
    }

    private static string NormalizeHost(string? host, string fallback)
    {
        string normalizedHost = host?.Trim() ?? string.Empty;
        return !string.IsNullOrWhiteSpace(normalizedHost) &&
               Uri.CheckHostName(normalizedHost) != UriHostNameType.Unknown
            ? normalizedHost
            : fallback;
    }

    private static string NormalizeCloudBaseUrl(string? value)
    {
        string candidate = value?.Trim() ?? string.Empty;
        if (candidate.Length == 0)
            return string.Empty;

        return Uri.TryCreate(candidate, UriKind.Absolute, out Uri? uri) &&
               (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp) &&
               string.IsNullOrEmpty(uri.UserInfo) &&
               string.IsNullOrEmpty(uri.Query) &&
               string.IsNullOrEmpty(uri.Fragment)
            ? candidate.TrimEnd('/')
            : string.Empty;
    }

    private static string NormalizeLlamaWebUiUrl(string? value)
    {
        string candidate = value?.Trim() ?? string.Empty;
        if (candidate.Length == 0)
            return string.Empty;

        return Uri.TryCreate(candidate, UriKind.Absolute, out Uri? uri) &&
               (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp) &&
               !string.IsNullOrWhiteSpace(uri.Host)
            ? uri.AbsoluteUri
            : string.Empty;
    }

    private static bool IsInvalidPathException(Exception exception) =>
        exception is ArgumentException or
            NotSupportedException or
            PathTooLongException or
            System.Security.SecurityException;
}