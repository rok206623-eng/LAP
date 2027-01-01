using LAP.Context.Budget;
using LAP.Context.Management;
using LAP.Context.Preparation;
using LAP.Context.Tokenization;
using LAP.Agent;
using LAP.Core.Chat;
using LAP.Core.Configuration;
using LAP.Core.Conversations;
using LAP.Core.Images;
using LAP.APP.ViewModels;
using System.Diagnostics;
using System.Windows.Controls;
using LAP.Models.Catalog;
using LAP.Models.Engines;
using LAP.Models.Engines.Api;
using LAP.Models.Engines.Common;
using LAP.Models.Resources;
using LAP.Models.Images;
using LAP.Models.Music;
using LAP.APP.Services;
using LAP.Storage;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace LAP.APP;

public partial class MainWindow : Window
{
    private static readonly TimeSpan ApiConnectionTimeout =
        TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ApiConnectionRetryDelay =
        TimeSpan.FromSeconds(1);

    private readonly IModelCatalog _modelCatalog;
    private readonly IInferenceEngine _engine;
    private readonly LocalModelCoordinator _localModelCoordinator;
    private ImageGenerationServerOptions _imageGenerationServerOptions =
        new(string.Empty, string.Empty, 0, string.Empty, string.Empty);
    private readonly ImageGenerationService _imageGenerationService;
    private readonly ImageUpscaleService _imageUpscaleService;
    private readonly MusicGenerationService _musicGenerationService;
    private readonly LapSettings _settings;
    private readonly ConfigurationService _configurationService;
    private readonly IConversationRepository _conversationRepository;
    private readonly IImageGenerationRepository _imageGenerationRepository;
    private readonly ResourceManager _resourceManager = new();
    private readonly WindowsResourceProbe _resourceProbe = new();
    private readonly GgufMetadataReader _ggufMetadataReader = new();

    private readonly HttpClient _httpClient;
    private readonly IInferenceApiClient _localApiClient;
    private IInferenceApiClient _apiClient;
    private IAgentModelClient? _agentModelClient;
    private readonly Dictionary<Guid, AgentOrchestrator> _agentOrchestrators = new();
    private readonly Dictionary<Guid, PowerShellSession> _powerShellSessions = new();
    private readonly AgentTodoStore _agentTodoStore = new();
    private IReadOnlyList<AgentToolDefinition>? _agentToolDefinitions;
    private ImageGenerationTool? _imageGenerationTool;
    private UpscaleImageTool? _upscaleImageTool;
    private MusicGenerationTool? _musicGenerationTool;
    private ImageSizePlan? _agentImageSizePlan;
    private readonly string _agentWorkspacePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "LAP",
        "Workspace");
    private readonly WindowsDpapiApiKeyStore _apiKeyStore = new();
    private bool IsCloudMode => string.Equals(
        _settings.ConnectionMode,
        "Cloud",
        StringComparison.OrdinalIgnoreCase);
    private bool IsInferenceReady =>
        _apiModelId is not null &&
        _contextManager is not null &&
        _contextBudget is not null &&
        (IsCloudMode || (_engine.State == EngineState.Running && _activeResourcePlan is { CanStart: true }));

    private Uri? _serverAddress;
    private string? _apiModelId;

    private int? _contextWindowTokens;
    private ContextManager? _contextManager;
    private ContextBudget? _contextBudget;
    private ResourcePlan? _currentResourcePlan;
    private ResourcePlan? _activeResourcePlan;
    private ModelResourceInfo? _currentModelResourceInfo;

    private CancellationTokenSource? _generationCancellation;
    private Task? _generationTask;
    private CancellationTokenSource? _apiConnectionCancellation;
    private Task? _apiConnectionTask;
    private readonly CancellationTokenSource _windowClosingCancellation = new();

    private readonly List<ChatMessage> _chatHistory = new();
    private readonly List<ChatMessage> _chatDisplay = new();
    private Paragraph? _lastMessageParagraph;
    // Ширина истории при последней перерисовке: карточки запросов зависят от ширины окна.
    private double _historyRenderWidth;
    // Статистика скорости потокового ответа и ссылки на элементы последнего сообщения.
    private readonly Dictionary<int, ChatGenerationStats> _generationStats = new();
    private Run? _lastStatsRun;
    private Button? _lastCopyButton;
    private Button? _lastRegenerateButton;
    // Редактируемое сообщение пользователя: индекс в _chatHistory и поле ввода в ленте.
    private int? _editingUserMessageIndex;
    private TextBox? _editMessageTextBox;
    // Один аудиоплеер чата на окно: MediaElement вне ленты сообщений.
    private readonly ChatMusicPlayer _musicPlayer;
    private readonly Dictionary<Guid, List<AgentMessage>> _agentHistories = new();

    // Живая цепочка инструментов текущего запуска Agent: видна в чате до сохранения истории.
    private readonly List<AgentMessage> _liveToolSteps = new();
    private readonly Dictionary<string, DateTimeOffset> _liveToolStartedAt = new(StringComparer.Ordinal);
    private Guid? _liveToolConversationId;
    private BlockUIContainer? _liveToolContainer;
    private bool _liveToolRunningFramePending;
    private bool _liveToolFinishPendingRender;
    private readonly List<string> _agentAllowedDirectories = new();
    private IReadOnlyList<Conversation> _conversations = Array.Empty<Conversation>();
    private Guid? _selectedConversationId;
    private int _persistedMessageCount;
    private bool _isChangingConversationSelection;
    private bool _hasUnsavedConversationChanges;
    private int _conversationLoadVersion;
    private bool _isLoadingConversation;
    private bool _isConversationMutationInProgress;
    private bool _isSavingUserMessage;
    private bool _isClosing;

    private bool _allowClose;
    private bool _restoringModelSelection;
    private bool _restoringConnectionMode;
    private bool _restoringStopOtherServerSetting;
    private bool _preserveSessionOnEngineStop;
    private bool _isApplyingCloudSettings;
    private bool _hasSavedCloudApiKey;
    private bool _resourceConfigurationLocked;
    private bool _isScanning;
    private ResourceMode _previousSelectedResourceMode = ResourceMode.Automatic;

    // Номера вкладок боковой навигации: чат, изображения и настройки (шестерёнка).
    private const int ChatTabIndex = 0;
    private const int ImagesTabIndex = 1;
    private const int SettingsTabIndex = 2;

    // Подпункты вкладки «Настройки и журнал».
    private const int SettingsModelIndex = 0;
    private const int SettingsConnectionIndex = 1;
    private const int SettingsMediaIndex = 2;
    private const int SettingsInterfaceIndex = 3;
    private const int SettingsAgentIndex = 4;
    private const int SettingsJournalIndex = 5;

    // Внешний вид окна: тема, акцент, масштаб (ui.json).
    private readonly UiAppearanceSettings _appearance = UiAppearanceSettings.Load();
    private bool _isUpdatingAppearanceControls;
    private bool _isApplyingAppearance;

    // Тестовый режим: Web UI llama.cpp в области чата.
    private bool _isLlamaWebChatActive;
    private Task? _llamaWebViewInitializationTask;
    private CancellationTokenSource? _llamaWebChatCancellation;
    private int _llamaWebChatLoadVersion;

    // Встроенный Web UI stable-diffusion.cpp (sd-server).
    private readonly StableDiffusionServerManager _sdServerManager = new();
    private readonly StableDiffusionImageSaveAdapter _sdImageSaveAdapter = new();
    private Task? _sdWebViewInitializationTask;
    private bool _isStartingSdServer;
    private bool _isLegacyImageGenerationActive;
    private bool _sdServerAutoStartAttempted;
    private int _sdWebLoadVersion;

    private bool IsResourceConfigurationLocked =>
        _resourceConfigurationLocked ||
        _engine.State is EngineState.Starting or EngineState.Running or EngineState.Stopping;

    public MainWindow()
        : this(
            new LapSettings(),
            new ConfigurationService(),
            new SqliteConversationRepository(),
            new SqliteImageGenerationRepository())
    {
    }

    internal MainWindow(
        LapSettings settings,
        ConfigurationService configurationService,
        IConversationRepository conversationRepository,
        IImageGenerationRepository imageGenerationRepository)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(configurationService);
        ArgumentNullException.ThrowIfNull(conversationRepository);
        ArgumentNullException.ThrowIfNull(imageGenerationRepository);

        InitializeComponent();
        _musicPlayer = new ChatMusicPlayer();
        _settings = settings;
        StableDiffusionExecutableTextBox.Text = settings.StableDiffusionExecutablePath;
        StableDiffusionModelTextBox.Text = settings.StableDiffusionModelPath;
        ImageOutputDirectoryText();

        _sdServerManager.StateChanged += SdServer_StateChanged;
        _sdServerManager.OutputReceived += (_, line) =>
        {
            App.Logger?.Debug($"[sd-server] {line}");
            Dispatcher.BeginInvoke(() => AppendLog($"[sd-server] {line}"));
        };
        _sdImageSaveAdapter.ImageSaved += (_, path) =>
        {
            App.Logger?.Information($"Изображение sd-server сохранено: {path}");
            Dispatcher.BeginInvoke(() => AppendLog($"Изображение сохранено: {path}"));
        };
        _sdImageSaveAdapter.SaveFailed += (_, message) =>
        {
            App.Logger?.Warning($"Сохранение изображения sd-server: {message}");
            Dispatcher.BeginInvoke(() =>
            {
                AppendLog($"Сохранение изображения: {message}");
                StatusText.Text = "Не удалось сохранить изображение (подробности в журнале).";
            });
        };

        _settings = settings;
        _configurationService = configurationService;
        _conversationRepository = conversationRepository;
        _imageGenerationRepository = imageGenerationRepository;

        _modelCatalog = new FileSystemModelCatalog();
        _engine = new LlamaCppProcessManager();

        _httpClient = new HttpClient
        {
            Timeout = Timeout.InfiniteTimeSpan
        };

        _localApiClient = new OpenAiCompatibleApiClient(_httpClient);
        _apiClient = _localApiClient;

        _engine.StateChanged += Engine_StateChanged;
        _engine.OutputReceived += Engine_OutputReceived;
        _localModelCoordinator = new LocalModelCoordinator(
            StartLocalEngineCoreAsync,
            StopLocalEngineCoreAsync,
            () => _engine.State,
            _sdServerManager,
            StopLocalEngineForImageOperationAsync)
        {
            StopOtherServerOnStart = _settings.StopOtherServerOnStart
        };
        _imageGenerationServerOptions = CreateImageGenerationServerOptions();
        _imageGenerationService = new ImageGenerationService(
            _localModelCoordinator,
            () => Volatile.Read(ref _imageGenerationServerOptions));
        _imageUpscaleService = new ImageUpscaleService(
            _localModelCoordinator,
            CreateImageUpscaleServerOptions);
        UpdateImageGenerationServerOptions();

        // ace-server живёт вне LocalModelCoordinator: llama-server и sd-server
        // музыкальный движок не останавливает и не восстанавливает.
        _musicGenerationService = new MusicGenerationService(CreateMusicGenerationServerOptions);
        _musicGenerationService.OutputReceived += (_, line) =>
        {
            App.Logger?.Debug($"[ace-server] {line}");
            Dispatcher.BeginInvoke(() => AppendLog($"[ace-server] {line}"));
        };

        DirectoryTextBox.Text = _settings.ModelsDirectory;
        ExecutablePathTextBox.Text = _settings.LlamaServerExecutablePath;
        HostTextBox.Text = _settings.Host;
        PortTextBox.Text = _settings.Port.ToString(CultureInfo.InvariantCulture);
        LlamaWebUiUrlTextBox.Text = _settings.LlamaWebUiUrl;
        AdditionalArgumentsTextBox.Text = _settings.AdditionalArguments;
        StableDiffusionExecutablePathTextBox.Text = _settings.StableDiffusionExecutablePath;
        StableDiffusionModelsDirectoryTextBox.Text = _settings.StableDiffusionModelsDirectory;
        SdServerExecutablePathTextBox.Text = _settings.StableDiffusionServerExecutablePath;
        SdServerPortTextBox.Text = _settings.StableDiffusionServerPort.ToString(CultureInfo.InvariantCulture);
        ImageOutputDirectoryTextBox.Text = _settings.ImageOutputDirectory;
        MusicOutputDirectoryText();
        AceStepExecutablePathTextBox.Text = _settings.AceStepExecutablePath;
        AceStepModelsDirectoryTextBox.Text = _settings.AceStepModelsDirectory;
        AceStepPortTextBox.Text = _settings.AceStepPort.ToString(CultureInfo.InvariantCulture);
        MusicOutputDirectoryTextBox.Text = _settings.MusicOutputDirectory;
        ContextSizeTextBox.Text = _settings.ContextSize.ToString(CultureInfo.InvariantCulture);
        GpuLayersTextBox.Text = _settings.GpuLayers.ToString(CultureInfo.InvariantCulture);
        ManualMaxTokensTextBox.Text = _settings.ManualMaxTokens.ToString(CultureInfo.InvariantCulture);
        ResourceModeComboBox.SelectedValue = _settings.ResourceMode;
        _restoringStopOtherServerSetting = true;
        StopOtherServerOnStartCheckBox.IsChecked = _settings.StopOtherServerOnStart;
        _restoringStopOtherServerSetting = false;
        CloudBaseUrlTextBox.Text = _settings.CloudBaseUrl;
        CloudModelIdTextBox.Text = _settings.CloudModelId;
        CloudContextWindowTextBox.Text = _settings.CloudContextWindowTokens.ToString(CultureInfo.InvariantCulture);
        CloudMaxOutputTextBox.Text = _settings.CloudMaxOutputTokens.ToString(CultureInfo.InvariantCulture);
        _restoringConnectionMode = true;
        ConnectionModeComboBox.SelectedValue = IsCloudMode ? "Cloud" : "Local";
        _restoringConnectionMode = false;
        ApplyConnectionModeUi();
        ChatModeComboBox.SelectedValue = "Standard";
        UpdateChatModeUi();
        _previousSelectedResourceMode = GetSelectedResourceMode();
        ApplyResourceModeUi();
        UpdateLlamaWebUiAutoHint();

        _agentAllowedDirectories.Add(_agentWorkspacePath);
        foreach (string directory in _settings.AgentAllowedDirectories ?? new List<string>())
        {
            if (!string.IsNullOrWhiteSpace(directory) &&
                !_agentAllowedDirectories.Contains(directory, StringComparer.OrdinalIgnoreCase))
            {
                _agentAllowedDirectories.Add(directory);
            }
        }
        _settings.AgentAllowedDirectories = new List<string>(_agentAllowedDirectories);
        AgentAllowedDirectoriesHintText.Text =
            $"Основная рабочая папка (всегда доступна): {_agentWorkspacePath}";
        AgentAllowedDirectoriesList.ItemsSource = _agentAllowedDirectories;
        AgentAutoApproveAllCheckBox.IsChecked = _settings.AgentAutoApproveAll;
        AgentInternetAccessCheckBox.IsChecked = _settings.AgentInternetAccessEnabled;
        AgentExtendedToolsCheckBox.IsChecked = _settings.AgentExtendedToolsEnabled;
        AgentComputerControlCheckBox.IsChecked = _settings.AgentComputerControlEnabled;
        AgentExtraCommandsTextBox.Text = _settings.AgentExtraPowerShellCommands;
        UpdateAgentDirectoryButtons();

        ApplyAppearance();
        UpdateEngineControls(_engine.State);
        UpdateSdServerUi();
        ShowHomePage();
        SyncSidebarNavigation();
    }

    private void ImageOutputDirectoryText()
    {
        if (string.IsNullOrWhiteSpace(_settings.ImageOutputDirectory))
            _settings.ImageOutputDirectory = Path.Combine(_settings.DataDirectory, "Images");
    }

    private void MusicOutputDirectoryText()
    {
        if (string.IsNullOrWhiteSpace(_settings.MusicOutputDirectory))
            _settings.MusicOutputDirectory = Path.Combine(_settings.DataDirectory, "Music");
    }

    /// <summary>
    /// Каталог сохранения из поля настроек: существующая папка или новый путь,
    /// который сервис генерации создаст при первой записи файла.
    /// </summary>
    private static string NormalizeOutputDirectoryForSave(string path, string fallback)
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
        catch (Exception)
        {
            return fallback;
        }
    }

    /// <summary>Поле каталога сразу меняет настройки: Agent и генерация видят новый путь без кнопки «Сохранить».</summary>
    private void OutputDirectoryTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!IsInitialized)
            return;

        ApplyOutputDirectorySettingsFromFields();
    }

    private async void OutputDirectoryTextBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized)
            return;

        ApplyOutputDirectorySettingsFromFields();
        await SaveSettingsAsync(showWarning: false);
    }

    private void ApplyOutputDirectorySettingsFromFields()
    {
        _settings.ImageOutputDirectory = NormalizeOutputDirectoryForSave(
            ImageOutputDirectoryTextBox.Text,
            _settings.ImageOutputDirectory);
        _settings.MusicOutputDirectory = NormalizeOutputDirectoryForSave(
            MusicOutputDirectoryTextBox.Text,
            _settings.MusicOutputDirectory);
        UpdateImageGenerationServerOptions();
    }

    /// <summary>Единый источник настроек ace-server для MusicGenerationService и Agent.</summary>
    private MusicGenerationServerOptions CreateMusicGenerationServerOptions()
    {
        string outputDirectory = _settings.MusicOutputDirectory ?? string.Empty;
        if (string.IsNullOrWhiteSpace(outputDirectory))
            outputDirectory = Path.Combine(_settings.DataDirectory, "Music");

        return new MusicGenerationServerOptions(
            _settings.AceStepExecutablePath ?? string.Empty,
            _settings.AceStepModelsDirectory ?? string.Empty,
            _settings.AceStepPort,
            outputDirectory);
    }

    private CancellationTokenSource? _imageCancellation;

    private ImageGenerationServerOptions CreateImageGenerationServerOptions()
    {
        // Единый источник конфигурации sd-server для Studio, ImageGenerationService и Agent:
        // та же модель stable-diffusion.cpp, что и у генерации Studio (StableDiffusionModelPath).
        string outputDirectory = _settings.ImageOutputDirectory ?? string.Empty;
        if (string.IsNullOrWhiteSpace(outputDirectory))
            outputDirectory = Path.Combine(_settings.DataDirectory, "Images");

        return new ImageGenerationServerOptions(
            _settings.StableDiffusionServerExecutablePath ?? string.Empty,
            _settings.StableDiffusionModelsDirectory ?? string.Empty,
            _settings.StableDiffusionServerPort,
            outputDirectory,
            _settings.StableDiffusionModelPath ?? string.Empty);
    }

    private void UpdateImageGenerationServerOptions()
    {
        Volatile.Write(ref _imageGenerationServerOptions, CreateImageGenerationServerOptions());
    }

    private ImageUpscaleServerOptions CreateImageUpscaleServerOptions()
    {
        string outputDirectory = _settings.ImageOutputDirectory ?? string.Empty;
        if (string.IsNullOrWhiteSpace(outputDirectory))
            outputDirectory = Path.Combine(_settings.DataDirectory, "Images");

        return new ImageUpscaleServerOptions(
            _settings.StableDiffusionExecutablePath ?? string.Empty,
            _settings.StableDiffusionModelsDirectory ?? string.Empty,
            outputDirectory);
    }

    private async void GenerateImageButton_Click(object sender, RoutedEventArgs e)
    {
        if (_imageCancellation is not null)
        {
            ImageStatusText.Text = "Генерация уже выполняется.";
            return;
        }

        if (!int.TryParse(ImageWidthTextBox.Text, out int width) || !int.TryParse(ImageHeightTextBox.Text, out int height) ||
            !int.TryParse(ImageCountTextBox.Text, out int count) || !int.TryParse(ImageStepsTextBox.Text, out int steps) ||
            !double.TryParse(ImageCfgTextBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double cfg) ||
            !long.TryParse(ImageSeedTextBox.Text, out long seed) ||
            width <= 0 || height <= 0 || count is < 1 or > 32 || steps <= 0 || cfg <= 0)
        {
            ImageStatusText.Text = "Проверь параметры генерации.";
            return;
        }

        string prompt = ImagePromptTextBox.Text;
        string negativePrompt = ImageNegativePromptTextBox.Text;
        string referenceImage = ImageReferenceImageTextBox.Text.Trim();
        string samplingMethod = ImageSamplingMethodTextBox.Text.Trim();
        string extraArguments = ImageExtraArgumentsTextBox.Text.Trim();

        if (string.IsNullOrWhiteSpace(prompt))
        {
            ImageStatusText.Text = "Укажи prompt.";
            return;
        }

        if (referenceImage.Length > 0 || samplingMethod.Length > 0 || extraArguments.Length > 0)
        {
            ImageStatusText.Text =
                "Генерация выполняется через sd-server и не поддерживает прежние параметры sd-cli " +
                "(исходное изображение, sampling method, дополнительные аргументы). Очисти эти поля.";
            return;
        }

        _imageCancellation = new CancellationTokenSource();
        GenerateImageButton.IsEnabled = false;
        CancelImageButton.IsEnabled = true;
        ImageStatusText.Text = "Подготовка к генерации...";
        try
        {
            // Общий сервис использует настройки sd-server с вкладки «Медиа-серверы».
            await SaveSettingsAsync(showWarning: false);
            UpdateImageGenerationServerOptions();

            string outputDirectory = _settings.ImageOutputDirectory;
            if (string.IsNullOrWhiteSpace(outputDirectory))
            {
                outputDirectory = Path.Combine(_settings.DataDirectory, "Images");
                _settings.ImageOutputDirectory = outputDirectory;
            }

            ImageProgressBar.Maximum = count;
            ImageProgressBar.Value = 0;
            ImageStatusText.Text = "Генерация запущена...";
            var request = new ImageGenerationServiceRequest(
                prompt, negativePrompt, width, height, steps, cfg, seed, count);
            ImageGenerationServiceResult result = await _imageGenerationService.GenerateAsync(
                request, _imageCancellation.Token);

            bool success = result.Success && !result.Cancelled;
            string? userError = success ? null : result.ErrorMessage;
            if (result.Cancelled)
                ImageStatusText.Text = "Генерация отменена.";
            else if (success)
            {
                ImageProgressBar.Value = result.ImagePaths.Count;
                ImageStatusText.Text = result.ImagePaths.Count == 1
                    ? $"Изображение готово: {result.ImagePaths[0]}"
                    : $"Изображения готовы ({result.ImagePaths.Count}): {outputDirectory}";
            }
            else
                ImageStatusText.Text = userError ?? "Ошибка генерации.";

            if (result.Cancelled)
                App.Logger?.Information("Генерация изображения отменена пользователем.");
            else if (!success)
                App.Logger?.Error($"Ошибка генерации изображения: {userError}");
            else
                App.Logger?.Information(
                    $"Изображение сгенерировано через sd-server: {string.Join(", ", result.ImagePaths)}");

            try
            {
                var record = new ImageGenerationRecord(
                    Guid.NewGuid(), DateTimeOffset.UtcNow,
                    _settings.StableDiffusionModelPath, prompt, negativePrompt,
                    width, height, steps, cfg, seed, count,
                    _settings.StableDiffusionServerExecutablePath, outputDirectory,
                    result.ImagePaths, success, userError);
                await _imageGenerationRepository.AddAsync(record);
            }
            catch (Exception ex)
            {
                App.Logger?.Error("Не удалось сохранить запись истории генерации изображения.", ex);
            }

            await RefreshImageHistoryAsync();
        }
        catch (OperationCanceledException)
        {
            ImageStatusText.Text = "Генерация отменена.";
        }
        catch (Exception ex)
        {
            ImageStatusText.Text = ex.Message;
            App.Logger?.Error("Ошибка генерации изображения.", ex);
        }
        finally
        {
            GenerateImageButton.IsEnabled = true;
            CancelImageButton.IsEnabled = false;
            _imageCancellation?.Dispose();
            _imageCancellation = null;
        }
    }

    private void CancelImageButton_Click(object sender, RoutedEventArgs e)
    {
        _imageCancellation?.Cancel();
    }

    // ------------------------------------------------------------------
    // Встроенный Web UI stable-diffusion.cpp (sd-server).
    // LAP запускает sd-server.exe на 127.0.0.1, ждёт готовности HTTP и
    // показывает Web UI сервера во вкладке «Изображения» через WebView2.
    // ------------------------------------------------------------------

    private async void MainTabControl_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsInitialized || !ReferenceEquals(e.OriginalSource, MainTabControl))
            return;

        SyncSidebarNavigation();

        // Вкладка «Изображения» (Web UI sd-server) — вторая по счёту.
        if (MainTabControl.SelectedIndex == ImagesTabIndex && !_isLegacyImageGenerationActive)
            await TryAutoStartSdServerAsync();
    }

    private void SettingsTabControl_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsInitialized || !ReferenceEquals(e.OriginalSource, SettingsTabControl))
            return;

        if (MainTabControl.SelectedIndex != SettingsTabIndex)
            MainTabControl.SelectedIndex = SettingsTabIndex;
    }

    private void NavListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsInitialized || !ReferenceEquals(e.OriginalSource, NavListBox))
            return;

        if (NavListBox.SelectedIndex < 0)
            return;

        if (MainTabControl.SelectedIndex != NavListBox.SelectedIndex)
            MainTabControl.SelectedIndex = NavListBox.SelectedIndex;
    }

    /// <summary>
    /// Шестерёнка: включена — открыты настройки и журнал, выключена — возврат в чат.
    /// </summary>
    private void SettingsGearButton_Click(object sender, RoutedEventArgs e)
    {
        if (SettingsGearButton.IsChecked == true)
            MainTabControl.SelectedIndex = SettingsTabIndex;
        else if (MainTabControl.SelectedIndex == SettingsTabIndex)
            MainTabControl.SelectedIndex = ChatTabIndex;
    }

    /// <summary>
    /// Открывает вкладку настроек на нужном подпункте (модель, подключение, медиа-серверы…).
    /// </summary>
    private void OpenSettingsSection(int index)
    {
        SettingsTabControl.SelectedIndex = index;
        MainTabControl.SelectedIndex = SettingsTabIndex;
        SyncSidebarNavigation();
    }

    /// <summary>
    /// Левая панель повторяет выбранную вкладку. Список разговоров виден только в чате.
    /// </summary>
    private void SyncSidebarNavigation()
    {
        if (MainTabControl.Items.Count == 0)
            return;

        if (MainTabControl.SelectedIndex < 0)
            MainTabControl.SelectedIndex = ChatTabIndex;

        // В боковом списке только «Чат» и «Изображения»; настройки открывает шестерёнка.
        int navIndex = MainTabControl.SelectedIndex <= ImagesTabIndex
            ? MainTabControl.SelectedIndex
            : -1;

        if (NavListBox.SelectedIndex != navIndex)
            NavListBox.SelectedIndex = navIndex;

        SettingsGearButton.IsChecked = MainTabControl.SelectedIndex == SettingsTabIndex;

        SidebarConversations.Visibility = MainTabControl.SelectedIndex == ChatTabIndex
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void LegacyImageGenerationToggleButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isLegacyImageGenerationActive)
        {
            _isLegacyImageGenerationActive = false;
            LegacyImageGenerationRoot.Visibility = Visibility.Collapsed;
            SdWebRoot.Visibility = Visibility.Visible;
            LegacyImageGenerationToggleButton.Content = "Открыть прежнюю генерацию (sd-cli)";
            StatusText.Text = "Web UI sd-server.";
            return;
        }

        _isLegacyImageGenerationActive = true;
        SdWebRoot.Visibility = Visibility.Collapsed;
        LegacyImageGenerationRoot.Visibility = Visibility.Visible;
        LegacyImageGenerationToggleButton.Content = "Вернуть Web UI sd-server";
        StatusText.Text = "Прежняя генерация sd-cli.";
        MainTabControl.SelectedIndex = ImagesTabIndex;
    }

    private async Task TryAutoStartSdServerAsync()
    {
        if (_sdServerAutoStartAttempted)
            return;

        if (_sdServerManager.State is StableDiffusionServerState.Starting or StableDiffusionServerState.Running)
            return;

        if ((_engine.State is EngineState.Starting or EngineState.Running or EngineState.Stopping) &&
            _settings.StopOtherServerOnStart)
        {
            // Не останавливаем llama-server автоматически при открытии вкладки.
            // Если взаимоисключение выключено, sd-server запускается рядом с llama-server.
            _sdServerAutoStartAttempted = true;
            StatusText.Text = "Автозапуск sd-server пропущен: llama-server работает.";
            return;
        }

        _sdServerAutoStartAttempted = true;
        if (SdServerExecutablePathTextBox.Text.Trim().Length == 0)
            return;

        await StartSdServerAsync();
    }

    private async void StartSdServerButton_Click(object sender, RoutedEventArgs e)
    {
        _sdServerAutoStartAttempted = true;
        await StartSdServerAsync();
    }

    private async void StopSdServerButton_Click(object sender, RoutedEventArgs e)
    {
        await StopSdServerAsync();
    }

    private async void ReloadSdWebUiButton_Click(object sender, RoutedEventArgs e)
    {
        await LoadSdWebUiAsync();
    }

    private async void SdWebRetryButton_Click(object sender, RoutedEventArgs e)
    {
        if (_sdServerManager.State == StableDiffusionServerState.Running)
            await LoadSdWebUiAsync();
        else
            await StartSdServerAsync();
    }

    private async Task StartSdServerAsync()
    {
        if (_sdServerManager.State is StableDiffusionServerState.Starting or StableDiffusionServerState.Running)
        {
            StatusText.Text = "sd-server уже запущен. Второй экземпляр не запускается.";
            return;
        }

        string executablePath = SdServerExecutablePathTextBox.Text.Trim();
        string modelsDirectory = StableDiffusionModelsDirectoryTextBox.Text.Trim();
        string portText = SdServerPortTextBox.Text.Trim();

        if (executablePath.Length == 0)
        {
            ShowSdWebOverlay(
                "sd-server не указан",
                "Укажи путь к sd-server.exe (сервер stable-diffusion.cpp со встроенным Web UI) на вкладке «Медиа-серверы».");
            return;
        }

        if (!File.Exists(executablePath))
        {
            ShowSdWebOverlay(
                "sd-server не найден",
                $"Файл не найден: {executablePath}\n\nУкажи путь к sd-server.exe на вкладке «Медиа-серверы».");
            return;
        }

        string fileName = Path.GetFileNameWithoutExtension(executablePath);
        if (fileName.Contains("sd-cli", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(fileName, "sd", StringComparison.OrdinalIgnoreCase))
        {
            ShowSdWebOverlay(
                "Нужен sd-server.exe",
                "Указан путь к sd-cli.exe. Для встроенного Web UI нужен отдельный сервер sd-server.exe.");
            return;
        }

        if (!int.TryParse(portText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int port) ||
            port is < 1 or > 65535)
        {
            ShowSdWebOverlay("Некорректный порт", "Укажи Port sd-server от 1 до 65535.");
            return;
        }

        if (modelsDirectory.Length == 0)
        {
            ShowSdWebOverlay(
                "Не указан каталог моделей",
                "Укажи «Каталог моделей sd-server (--model-dir)» на вкладке «Медиа-серверы».");
            return;
        }

        if (!Directory.Exists(modelsDirectory))
        {
            ShowSdWebOverlay(
                "Каталог моделей не найден",
                $"Папка не найдена: {modelsDirectory}\n\nУкажи существующий каталог моделей sd-server на вкладке «Медиа-серверы».");
            return;
        }

        string outputDirectory = ImageOutputDirectoryTextBox.Text.Trim();
        if (outputDirectory.Length == 0)
            outputDirectory = _settings.ImageOutputDirectory;
        if (string.IsNullOrWhiteSpace(outputDirectory))
            outputDirectory = Path.Combine(_settings.DataDirectory, "Images");
        string? serverOutputDirectory = null;
        try
        {
            serverOutputDirectory = Path.GetFullPath(outputDirectory);
            outputDirectory = serverOutputDirectory;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or System.Security.SecurityException)
        {
            // Некорректный путь: ошибка будет показана при сохранении результата.
        }

        _isStartingSdServer = true;
        UpdateSdServerUi();
        ShowSdWebOverlay(
            "Запуск sd-server",
            $"Запуск sd-server: {executablePath}\nМодели: {modelsDirectory}\nСохранение изображений: {outputDirectory}\nАдрес: http://127.0.0.1:{port}/");
        StatusText.Text = "Запуск sd-server...";

        try
        {
            await SaveSettingsAsync(showWarning: false);
            ImageGenerationServerOptions serverOptions = Volatile.Read(ref _imageGenerationServerOptions);
            LocalModelOperationResult operationResult = await _localModelCoordinator.StartSdServerAsync(
                executablePath,
                modelsDirectory,
                port,
                serverOutputDirectory,
                _windowClosingCancellation.Token,
                serverOptions.ModelSpec);

            if (_windowClosingCancellation.IsCancellationRequested)
                return;

            StableDiffusionServerStartResult? startResult = operationResult.SdServerResult;
            if (operationResult.Outcome == LocalModelOperationOutcome.Failed ||
                startResult is not { Started: true })
            {
                string error =
                    startResult?.ErrorMessage ??
                    operationResult.ErrorMessage ??
                    "Не удалось запустить sd-server.";
                App.Logger?.Error($"Ошибка запуска sd-server: {error}");
                ShowSdWebOverlay("sd-server не запущен", error);
                StatusText.Text = "Ошибка запуска sd-server.";
                return;
            }

            if (startResult.Address is not null && outputDirectory.Length > 0)
            {
                _sdImageSaveAdapter.Attach(
                    startResult.Address,
                    outputDirectory,
                    _windowClosingCancellation.Token);
            }

            if (!startResult.WebUiAvailable)
            {
                App.Logger?.Warning("sd-server запущен, но встроенный Web UI не найден.");
                ShowSdWebOverlay(
                    "Встроенный Web UI не найден",
                    "sd-server запущен и отвечает по HTTP, но встроенная страница Web UI не найдена.\n\n" +
                    "Скорее всего, sd-server собран без встроенного Web UI. Пересобери sd-server с параметром " +
                    "SD_SERVER_BUILD_FRONTEND=ON (нужны Node.js и pnpm) или используй сборку с Web UI.\n\n" +
                    "Сервер можно остановить кнопкой «Остановить».");
                StatusText.Text = "sd-server: встроенный Web UI не найден.";
                return;
            }

            await LoadSdWebUiAsync();
        }
        catch (OperationCanceledException)
        {
            // Закрытие LAP.
        }
        catch (Exception ex)
        {
            App.Logger?.Error("Ошибка запуска sd-server.", ex);
            ShowSdWebOverlay("sd-server не запущен", "Ошибка запуска sd-server:\n\n" + ex.Message);
            StatusText.Text = "Ошибка запуска sd-server.";
        }
        finally
        {
            _isStartingSdServer = false;
            UpdateSdServerUi();
        }
    }

    private async Task StopSdServerAsync()
    {
        _sdImageSaveAdapter.Detach();

        try
        {
            LocalModelOperationResult result = await _localModelCoordinator.StopSdServerAsync();
            if (result.Outcome == LocalModelOperationOutcome.Failed)
            {
                string error = result.ErrorMessage ?? "Не удалось остановить sd-server.";
                App.Logger?.Error($"Ошибка остановки sd-server: {error}");
                ShowSdWebOverlay("sd-server не остановлен", error);
                UpdateSdServerUi();
                StatusText.Text = "Ошибка остановки sd-server.";
                return;
            }
        }
        catch (Exception ex)
        {
            App.Logger?.Error("Ошибка остановки sd-server.", ex);
            ShowSdWebOverlay(
                "sd-server не остановлен",
                "Ошибка остановки sd-server:\n\n" + ex.Message);
            UpdateSdServerUi();
            StatusText.Text = "Ошибка остановки sd-server.";
            return;
        }

        _sdWebLoadVersion++;
        ShowSdWebOverlay(
            "Web UI stable-diffusion.cpp",
            "Сервер остановлен. Нажми «Запустить сервер», чтобы снова открыть Web UI.");
        UpdateSdServerUi();
        StatusText.Text = "sd-server остановлен.";
    }

    private void SdServer_StateChanged(object? sender, StableDiffusionServerState state)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => HandleSdServerStateChanged(state));
            return;
        }

        HandleSdServerStateChanged(state);
    }

    private void HandleSdServerStateChanged(StableDiffusionServerState state)
    {
        if (_isClosing)
            return;

        UpdateSdServerUi();

        if (state == StableDiffusionServerState.Stopped)
        {
            // Сервер остановлен не кнопкой (например, координатором перед запуском llama-server).
            _sdImageSaveAdapter.Detach();
            _sdWebLoadVersion++;
            ShowSdWebOverlay(
                "Web UI stable-diffusion.cpp",
                "Сервер остановлен. Нажми «Запустить сервер», чтобы снова открыть Web UI.");
        }
        else if (state == StableDiffusionServerState.Faulted &&
            _sdServerManager.LastError is { Length: > 0 } error)
        {
            string message = error.Length > 400 ? error[..400] + "…" : error;
            ShowSdWebOverlay(
                "sd-server остановился",
                "Сервер sd-server завершился с ошибкой.\n\n" + message);
            StatusText.Text = "Ошибка sd-server.";
        }
    }

    private void UpdateSdServerUi()
    {
        if (SdServerStatusText is null)
            return;

        StableDiffusionServerState state = _sdServerManager.State;
        SdServerStatusText.Text = state switch
        {
            StableDiffusionServerState.Starting => "Запуск sd-server...",
            StableDiffusionServerState.Running when _sdServerManager.WebUiAvailable && _sdServerManager.BaseAddress is not null
                => $"Web UI: {_sdServerManager.BaseAddress}",
            StableDiffusionServerState.Running => "sd-server запущен, Web UI недоступен",
            StableDiffusionServerState.Stopping => "Остановка sd-server...",
            StableDiffusionServerState.Faulted => "Ошибка sd-server (подробности в журнале)",
            _ => "Сервер остановлен"
        };

        StartSdServerButton.IsEnabled =
            (state is StableDiffusionServerState.Stopped or StableDiffusionServerState.Faulted) &&
            !_isStartingSdServer;
        StopSdServerButton.IsEnabled =
            state is StableDiffusionServerState.Starting or StableDiffusionServerState.Running;
        ReloadSdWebUiButton.IsEnabled =
            state == StableDiffusionServerState.Running && _sdServerManager.WebUiAvailable;
    }

    private void ShowSdWebOverlay(string title, string message)
    {
        SdWebView.Visibility = Visibility.Collapsed;
        SdWebOverlayTitle.Text = title;
        SdWebOverlayText.Text = message;
        SdWebOverlay.Visibility = Visibility.Visible;
    }

    private async Task LoadSdWebUiAsync()
    {
        int loadVersion = ++_sdWebLoadVersion;

        if (_sdServerManager.State != StableDiffusionServerState.Running ||
            _sdServerManager.BaseAddress is not { } address)
        {
            ShowSdWebOverlay("Web UI sd-server", "Сервер sd-server не запущен. Нажми «Запустить сервер».");
            return;
        }

        if (!_sdServerManager.WebUiAvailable)
        {
            ShowSdWebOverlay(
                "Встроенный Web UI не найден",
                "Сервер sd-server запущен, но встроенная страница Web UI не найдена. " +
                "Пересобери sd-server с встроенным Web UI (SD_SERVER_BUILD_FRONTEND=ON).");
            return;
        }

        SdWebOverlayTitle.Text = "Web UI sd-server";
        SdWebOverlayText.Text = $"Загрузка Web UI: {address}";
        SdWebOverlay.Visibility = Visibility.Visible;
        SdWebView.Visibility = Visibility.Visible;
        StatusText.Text = $"Загрузка Web UI sd-server: {address}";

        try
        {
            await EnsureSdWebViewInitializedAsync();
        }
        catch (Exception ex)
        {
            _sdWebViewInitializationTask = null;
            if (loadVersion != _sdWebLoadVersion)
                return;

            App.Logger?.Error("Не удалось инициализировать WebView2 для sd-server.", ex);
            ShowSdWebOverlay(
                "Web UI sd-server недоступен",
                "Не удалось запустить встроенный браузер WebView2. " +
                "Проверь, что установлен Microsoft Edge WebView2 Runtime.\n\n" + ex.Message);
            StatusText.Text = "Web UI sd-server: ошибка WebView2.";
            return;
        }

        if (loadVersion != _sdWebLoadVersion || _isClosing)
            return;

        bool loaded = await NavigateSdWebViewAsync(address, _windowClosingCancellation.Token);
        if (loadVersion != _sdWebLoadVersion || _isClosing)
            return;

        if (loaded)
        {
            SdWebOverlay.Visibility = Visibility.Collapsed;
            SdWebView.Visibility = Visibility.Visible;
            StatusText.Text = $"Web UI sd-server открыт: {address}";
            return;
        }

        ShowSdWebOverlay(
            "Web UI sd-server недоступен",
            $"Не удалось открыть {address}. Нажми «Повторить» или проверь журнал sd-server.");
        StatusText.Text = "Не удалось открыть Web UI sd-server.";
    }

    private Task EnsureSdWebViewInitializedAsync()
    {
        if (SdWebView.CoreWebView2 is not null)
            return Task.CompletedTask;

        _sdWebViewInitializationTask ??= InitializeSdWebViewAsync();
        return _sdWebViewInitializationTask;
    }

    private async Task InitializeSdWebViewAsync()
    {
        string userDataFolder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "LAP",
            "WebView2");
        Directory.CreateDirectory(userDataFolder);

        CoreWebView2Environment environment = await CoreWebView2Environment.CreateAsync(
            browserExecutableFolder: null,
            userDataFolder: userDataFolder);

        await SdWebView.EnsureCoreWebView2Async(environment);

        CoreWebView2 core = SdWebView.CoreWebView2;
        core.Settings.AreDevToolsEnabled = false;
        core.Settings.IsStatusBarEnabled = false;
        core.NewWindowRequested += SdWebView_NewWindowRequested;
        core.WebResourceResponseReceived += SdWebView_WebResourceResponseReceived;
    }

    // Studio (Web UI sd-server) не сохраняет результаты обычных заданий на диск сервера:
    // она получает их из GET /sdcpp/v1/jobs/{id} и показывает в браузере. Адаптер LAP
    // узнаёт ID задания из ответа POST /sdcpp/v1/img_gen и сохраняет оригинальные байты
    // результата в выбранный пользователем каталог.
    private async void SdWebView_WebResourceResponseReceived(
        object? sender,
        CoreWebView2WebResourceResponseReceivedEventArgs e)
    {
        try
        {
            if (_sdServerManager.BaseAddress is not { } baseAddress)
                return;

            if (!Uri.TryCreate(e.Request.Uri, UriKind.Absolute, out Uri? requestUri))
                return;

            if (Uri.Compare(
                    requestUri,
                    baseAddress,
                    UriComponents.SchemeAndServer,
                    UriFormat.Unescaped,
                    StringComparison.OrdinalIgnoreCase) != 0)
            {
                return;
            }

            if (!string.Equals(e.Request.Method, "POST", StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(
                    requestUri.AbsolutePath.TrimEnd('/'),
                    "/sdcpp/v1/img_gen",
                    StringComparison.OrdinalIgnoreCase) ||
                e.Response.StatusCode is < 200 or >= 300)
            {
                return;
            }

            using Stream? content = await e.Response.GetContentAsync();
            if (content is null)
                return;

            using var reader = new StreamReader(content, Encoding.UTF8);
            string body = await reader.ReadToEndAsync();
            string? jobId = StableDiffusionImageSaveAdapter.TryReadJobId(body);
            if (jobId is not null)
                _sdImageSaveAdapter.TrackJob(jobId);
        }
        catch (Exception ex)
        {
            App.Logger?.Debug($"Не удалось прочитать ответ Web UI sd-server: {ex.Message}");
        }
    }

    private async Task<bool> NavigateSdWebViewAsync(
        Uri serverAddress,
        CancellationToken cancellationToken)
    {
        CoreWebView2 core = SdWebView.CoreWebView2;
        var completion = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        ulong expectedNavigationId = 0;

        void NavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
        {
            expectedNavigationId = e.NavigationId;
        }

        void NavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
        {
            if (expectedNavigationId != 0 && e.NavigationId == expectedNavigationId)
                completion.TrySetResult(e.IsSuccess);
        }

        core.NavigationStarting += NavigationStarting;
        core.NavigationCompleted += NavigationCompleted;

        using var timeoutCancellation =
            CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCancellation.CancelAfter(TimeSpan.FromSeconds(30));

        try
        {
            using (timeoutCancellation.Token.Register(() => completion.TrySetCanceled()))
            {
                core.Navigate(serverAddress.AbsoluteUri);
                try
                {
                    return await completion.Task;
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    return false;
                }
            }
        }
        finally
        {
            core.NavigationStarting -= NavigationStarting;
            core.NavigationCompleted -= NavigationCompleted;
        }
    }

    private void SdWebView_NewWindowRequested(
        object? sender,
        CoreWebView2NewWindowRequestedEventArgs e)
    {
        if (!Uri.TryCreate(e.Uri, UriKind.Absolute, out Uri? target))
            return;

        // Ссылки в пределах Web UI sd-server открываем в этом же WebView.
        Uri? baseAddress = _sdServerManager.BaseAddress;
        if (baseAddress is not null &&
            Uri.Compare(
                target,
                baseAddress,
                UriComponents.SchemeAndServer,
                UriFormat.Unescaped,
                StringComparison.OrdinalIgnoreCase) == 0)
        {
            e.Handled = true;
            SdWebView.CoreWebView2?.Navigate(target.AbsoluteUri);
            return;
        }

        // Внешние ссылки открываем в системном браузере.
        if (target.Scheme is "http" or "https")
        {
            e.Handled = true;
            try
            {
                Process.Start(new ProcessStartInfo(target.AbsoluteUri) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                App.Logger?.Error("Не удалось открыть ссылку из Web UI sd-server.", ex);
            }
        }
    }

    private void RepeatImageGeneration_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ImageHistoryItem item })
        {
            StableDiffusionExecutableTextBox.Text = item.ExecutablePath;
            StableDiffusionModelTextBox.Text = item.ModelPath;
            ImagePromptTextBox.Text = item.Prompt;
            ImageNegativePromptTextBox.Text = item.NegativePrompt;
            ImageWidthTextBox.Text = item.Width.ToString();
            ImageHeightTextBox.Text = item.Height.ToString();
            ImageStepsTextBox.Text = item.Steps.ToString();
            ImageCfgTextBox.Text = item.CfgScale.ToString(CultureInfo.InvariantCulture);
            ImageSeedTextBox.Text = item.Seed.ToString();
            ImageCountTextBox.Text = item.Count.ToString();
            ImageStatusText.Text = "Параметры загружены. Нажмите «Генерировать» для повтора.";
        }
    }

    private void OpenImageFolder_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ImageHistoryItem item })
        {
            string dir = item.ResultPaths.Count > 0 ? Path.GetDirectoryName(item.ResultPaths[0]) ?? item.OutputDirectory : item.OutputDirectory;
            if (Directory.Exists(dir))
                Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true });
        }
    }

    private async void DeleteImageHistory_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ImageHistoryItem item })
        {
            MessageBoxResult confirmation = MessageBox.Show(
                $"Удалить запись из истории?\n{item.Prompt}\n\nФайлы изображения будут удалены с диска, если они существуют.",
                "Удаление",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);
            if (confirmation != MessageBoxResult.Yes)
                return;

            var failedFiles = new List<string>();
            foreach (string path in item.ResultPaths
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .Distinct(StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    // Отсутствующий файл не мешает удалению записи.
                    if (File.Exists(path))
                        File.Delete(path);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                    or NotSupportedException or ArgumentException)
                {
                    failedFiles.Add(path);
                    App.Logger?.Warning($"Не удалось удалить файл изображения «{path}»: {ex.Message}");
                }
            }

            try
            {
                bool deleted = await _imageGenerationRepository.DeleteAsync(
                    item.Id, _windowClosingCancellation.Token);
                await RefreshImageHistoryAsync();
                if (!deleted)
                    ImageStatusText.Text = "Запись уже была удалена из истории.";
                else if (failedFiles.Count > 0)
                    ImageStatusText.Text = "Запись удалена из истории, но некоторые файлы не удалось удалить с диска. Подробности в логе.";
                else
                    ImageStatusText.Text = "Запись удалена из истории.";
            }
            catch (OperationCanceledException) when (_windowClosingCancellation.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                App.Logger?.Error("Не удалось удалить запись истории изображений.", ex);
                ImageStatusText.Text = "Не удалось удалить запись из истории.";
                MessageBox.Show(ex.Message, "Удаление записи", MessageBoxButton.OK, MessageBoxImage.Warning);
                await RefreshImageHistoryAsync();
            }
        }
    }

    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(
        IntPtr hwnd,
        int attribute,
        ref int attributeValue,
        int attributeSize);

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        ApplyWindowChrome();
    }

    /// <summary>Цвет строки заголовка окна в тон текущей теме (Windows 10/11).</summary>
    private void ApplyWindowChrome()
    {
        try
        {
            IntPtr handle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            if (handle == IntPtr.Zero)
                return;

            bool light = string.Equals(_appearance.Theme, "Light", StringComparison.Ordinal);
            int enabled = light ? 0 : 1;
            int result = DwmSetWindowAttribute(handle, 20, ref enabled, sizeof(int));
            if (result != 0)
                DwmSetWindowAttribute(handle, 19, ref enabled, sizeof(int));

            // Windows 11: цвет заголовка, текста и рамки окна (COLORREF = 0x00BBGGRR).
            int captionColor = light ? 0x00F7F5F4 : 0x00100C0B;
            int captionTextColor = light ? 0x00231D1B : 0x00F1EDEC;
            int borderColor = light ? 0x00E8E1DF : 0x00342A26;
            DwmSetWindowAttribute(handle, 35, ref captionColor, sizeof(int));
            DwmSetWindowAttribute(handle, 36, ref captionTextColor, sizeof(int));
            DwmSetWindowAttribute(handle, 34, ref borderColor, sizeof(int));
        }
        catch (Exception ex)
        {
            App.Logger?.Error("Не удалось применить цвет строки заголовка окна.", ex);
        }
    }

    // ------------------------------------------------------------------
    // Внешний вид: тема, акцент, масштаб интерфейса и размер текста чата.
    // ------------------------------------------------------------------

    private void ApplyAppearance()
    {
        if (_isApplyingAppearance)
            return;

        _isApplyingAppearance = true;
        try
        {
            _appearance.Normalize();
            bool light = string.Equals(_appearance.Theme, "Light", StringComparison.Ordinal);

            SetBrush("BackgroundBrush", light ? "#F4F5F7" : "#0B0C10");
            SetBrush("SurfaceBrush", light ? "#FFFFFF" : "#12141A");
            SetBrush("SurfaceRaisedBrush", light ? "#EEEFF3" : "#1B1E26");
            SetBrush("InputBrush", light ? "#F7F8FA" : "#0E1015");
            SetBrush("BorderBrush", light ? "#DFE1E8" : "#262A34");
            SetBrush("TextBrush", light ? "#1B1D23" : "#ECEDF1");
            SetBrush("MutedBrush", light ? "#666C7B" : "#8D93A1");
            SetBrush("SubtleBrush", light ? "#EFF0F4" : "#191C24");
            SetBrush("SelectedBrush", light ? "#E6E8F0" : "#222633");
            SetBrush("HoverBrush", light ? "#E9EBF1" : "#232732");
            SetBrush("HoverBorderBrush", light ? "#C4C9D4" : "#3A4050");
            SetBrush("ArrowBrush", light ? "#5C6270" : "#9AA0AE");
            SetBrush("ScrollThumbBrush", light ? "#C6CAD4" : "#343949");
            SetBrush("ScrollThumbHoverBrush", light ? "#A9AEBB" : "#4A5064");
            SetBrush("ScrollThumbDragBrush", light ? "#8B91A0" : "#666D86");
            SetBrush("SuccessBrush", light ? "#1E9E63" : "#43D695");
            SetBrush("WarningBrush", light ? "#B26A00" : "#F2B84B");
            SetBrush("DangerBrush", light ? "#D14343" : "#F87171");

            (string accentHex, string accentHoverHex, string accentForegroundHex) =
                GetAccentPalette(_appearance.Accent);
            Color accent = ParseColor(accentHex);
            Color surface = ParseColor(light ? "#FFFFFF" : "#12141A");
            Color accentSoft = Blend(surface, accent, light ? 0.16 : 0.20);
            SetBrush("AccentBrush", accent);
            SetBrush("AccentHoverBrush", ParseColor(accentHoverHex));
            SetBrush("AccentForegroundBrush", ParseColor(accentForegroundHex));
            SetBrush("AccentSoftBrush", accentSoft);

            ChatHistoryView.FontSize = _appearance.ChatFontSize;
            ChatInputTextBox.FontSize = _appearance.ChatFontSize;

            double scale = _appearance.Scale;
            RootLayout.LayoutTransform = Math.Abs(scale - 1.0) < 0.001
                ? Transform.Identity
                : new ScaleTransform(scale, scale);

            Color windowColor = ParseColor(light ? "#F4F5F7" : "#0B0C10");
            var webViewBackground = System.Drawing.Color.FromArgb(
                255, windowColor.R, windowColor.G, windowColor.B);
            LlamaWebView.DefaultBackgroundColor = webViewBackground;
            SdWebView.DefaultBackgroundColor = webViewBackground;

            ApplyWindowChrome();
            UpdateAppearanceControls();
            UpdateChatEngineBar(_engine.State);
            RefreshChatColorsAfterAppearanceChange();
        }
        finally
        {
            _isApplyingAppearance = false;
        }
    }

    /// <summary>Перерисовывает историю чата, чтобы элементы, созданные в коде, получили новые цвета темы.</summary>
    private void RefreshChatColorsAfterAppearanceChange()
    {
        if (_chatHistory.Count == 0 || ChatHistoryView is null)
            return;

        bool isGenerating = _chatHistory.Any(message =>
            message.Role == ChatRole.Assistant &&
            message.GenerationStatus == AssistantGenerationStatus.InProgress);
        if (isGenerating || _generationCancellation is not null || _editMessageTextBox is not null ||
            _isSavingUserMessage || _isLoadingConversation || _isConversationMutationInProgress)
            return;

        RenderChatHistory();
    }

    private void UpdateAppearanceControls()
    {
        if (ThemeComboBox is null || ScaleComboBox is null || ChatFontSizeSlider is null ||
            AccentSwatchesPanel is null || ChatFontSizeValueText is null ||
            PreviewUserText is null || PreviewAssistantText is null)
            return;

        _isUpdatingAppearanceControls = true;
        try
        {
            ThemeComboBox.SelectedValue = _appearance.Theme;
            ScaleComboBox.SelectedValue = _appearance.Scale.ToString("0.0", CultureInfo.InvariantCulture);
            ChatFontSizeSlider.Value = _appearance.ChatFontSize;
            foreach (RadioButton swatch in AccentSwatchesPanel.Children.OfType<RadioButton>())
            {
                swatch.IsChecked = string.Equals(
                    swatch.Tag as string,
                    _appearance.Accent,
                    StringComparison.Ordinal);
            }

            ChatFontSizeValueText.Text = $"{_appearance.ChatFontSize:0} px";
            PreviewUserText.FontSize = _appearance.ChatFontSize;
            PreviewAssistantText.FontSize = _appearance.ChatFontSize;
        }
        finally
        {
            _isUpdatingAppearanceControls = false;
        }
    }

    private void ThemeComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isUpdatingAppearanceControls || !IsInitialized)
            return;

        string theme = ThemeComboBox.SelectedValue as string == "Light" ? "Light" : "Dark";
        if (string.Equals(_appearance.Theme, theme, StringComparison.Ordinal))
            return;

        _appearance.Theme = theme;
        _appearance.Save();
        ApplyAppearance();
    }

    private void AccentSwatch_Checked(object sender, RoutedEventArgs e)
    {
        if (_isUpdatingAppearanceControls || !IsInitialized)
            return;

        if (sender is not RadioButton radio || radio.IsChecked != true || radio.Tag is not string accent)
            return;
        if (string.Equals(_appearance.Accent, accent, StringComparison.Ordinal))
            return;

        _appearance.Accent = accent;
        _appearance.Save();
        ApplyAppearance();
    }

    private void ScaleComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isUpdatingAppearanceControls || !IsInitialized)
            return;

        if (ScaleComboBox.SelectedValue is not string scaleText ||
            !double.TryParse(scaleText, NumberStyles.Float, CultureInfo.InvariantCulture, out double scale))
            return;

        double normalizedScale = Math.Round(scale, 1);
        if (Math.Abs(_appearance.Scale - normalizedScale) < 0.001)
            return;

        _appearance.Scale = normalizedScale;
        _appearance.Save();
        ApplyAppearance();
    }

    private void ChatFontSizeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isUpdatingAppearanceControls || !IsInitialized)
            return;

        double fontSize = Math.Round(e.NewValue);
        if (Math.Abs(_appearance.ChatFontSize - fontSize) < 0.01)
            return;

        _appearance.ChatFontSize = fontSize;
        _appearance.Save();
        ApplyAppearance();
    }

    private void ResetAppearanceButton_Click(object sender, RoutedEventArgs e)
    {
        _appearance.Theme = "Dark";
        _appearance.Accent = "Indigo";
        _appearance.Scale = 1.0;
        _appearance.ChatFontSize = 14;
        _appearance.Save();
        ApplyAppearance();
    }

    private static (string Accent, string Hover, string Foreground) GetAccentPalette(string accent) =>
        accent switch
        {
            "Emerald" => ("#45D39A", "#5FE0AC", "#06140E"),
            "Violet" => ("#B18CFF", "#C2A4FF", "#120A1F"),
            "Amber" => ("#FFB454", "#FFC36F", "#1F1300"),
            "Rose" => ("#FF8BA7", "#FFA0B8", "#24060E"),
            "Graphite" => ("#E8E9ED", "#F4F5F7", "#101114"),
            _ => ("#8B97FF", "#A0AAFF", "#0B0C10")
        };

    private void SetBrush(string key, string hex) => SetBrush(key, ParseColor(hex));

    // Кисти в стилях WPF замораживаются, поэтому цвет меняем заменой ресурса:
    // все элементы используют DynamicResource и сразу получают новую кисть.
    private void SetBrush(string key, Color color)
    {
        Resources[key] = new SolidColorBrush(color);
    }

    private static Color ParseColor(string hex) =>
        (Color)ColorConverter.ConvertFromString(hex);

    private static Color Blend(Color from, Color to, double amount)
    {
        amount = Math.Clamp(amount, 0.0, 1.0);
        return Color.FromRgb(
            (byte)Math.Round(from.R + (to.R - from.R) * amount),
            (byte)Math.Round(from.G + (to.G - from.G) * amount),
            (byte)Math.Round(from.B + (to.B - from.B) * amount));
    }

    private bool IsAgentMode => string.Equals(
        ChatModeComboBox.SelectedValue as string,
        "Agent",
        StringComparison.OrdinalIgnoreCase);

    private void ChatModeComboBox_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        UpdateChatModeUi();
    }

    private void UpdateChatModeUi()
    {
        if (ChatModeComboBox is null)
            return;

        bool agentMode = IsAgentMode;
        if (agentMode)
        {
            StatusText.Text = $"Agent-режим. Разрешённая рабочая папка: {_agentWorkspacePath}";
        }

        UpdateAgentContextUsage();
    }

    // ------------------------------------------------------------------
    // Тестовый режим: Web UI llama.cpp.
    // В этом режиме вкладка «Чат» полностью показывает Web UI llama.cpp;
    // встроенный чат LAP скрыт до нажатия «Вернуть чат LAP».
    // ------------------------------------------------------------------

    private async void ChatWebUiToggleButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isLlamaWebChatActive)
        {
            SwitchToLapChatInterface();
            MainTabControl.SelectedIndex = ChatTabIndex;
            return;
        }

        await SwitchToLlamaWebUiAsync();
        if (_isLlamaWebChatActive)
            MainTabControl.SelectedIndex = ChatTabIndex;
    }

    private async Task SwitchToLlamaWebUiAsync()
    {
        if (_generationCancellation is not null ||
            _isSavingUserMessage ||
            _isConversationMutationInProgress ||
            _isLoadingConversation)
        {
            StatusText.Text = "Нельзя открыть Web UI во время генерации, сохранения или загрузки разговора.";
            return;
        }

        if (!TryApplyLlamaWebUiUrlFromField(out string urlError))
        {
            StatusText.Text = "Web UI llama.cpp: некорректный адрес.";
            MessageBox.Show(
                urlError,
                "Адрес Web UI llama.cpp",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        await SaveSettingsAsync(showWarning: false);
        UpdateLlamaWebUiAutoHint();

        _isLlamaWebChatActive = true;
        LapChatRoot.Visibility = Visibility.Collapsed;
        LlamaWebChatHost.Visibility = Visibility.Visible;
        ChatWebUiToggleButton.Content = "Вернуть чат LAP";
        UpdateEngineControls(_engine.State);

        await LoadLlamaWebUiAsync();
    }

    private void SwitchToLapChatInterface()
    {
        _isLlamaWebChatActive = false;
        _llamaWebChatLoadVersion++;
        CancelLlamaWebChatLoading();

        LlamaWebView.Visibility = Visibility.Collapsed;
        LlamaWebChatOverlay.Visibility = Visibility.Collapsed;
        LlamaWebChatHost.Visibility = Visibility.Collapsed;
        LapChatRoot.Visibility = Visibility.Visible;
        ChatWebUiToggleButton.Content = "Открыть Web UI";

        StatusText.Text = "Встроенный чат LAP.";
        UpdateEngineControls(_engine.State);
    }

    private async void LlamaWebChatRetryButton_Click(object sender, RoutedEventArgs e)
    {
        await LoadLlamaWebUiAsync();
    }

    private async void LlamaWebUiApplyButton_Click(object sender, RoutedEventArgs e)
    {
        await ApplyLlamaWebUiUrlAsync();
    }

    private async void LlamaWebUiUrlTextBox_KeyDown(
        object sender,
        System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != System.Windows.Input.Key.Enter)
            return;

        e.Handled = true;
        await ApplyLlamaWebUiUrlAsync();
    }

    private void LlamaWebUiAutoSource_TextChanged(
        object sender,
        System.Windows.Controls.TextChangedEventArgs e)
    {
        UpdateLlamaWebUiAutoHint();
    }

    private async Task ApplyLlamaWebUiUrlAsync()
    {
        if (!TryApplyLlamaWebUiUrlFromField(out string error))
        {
            StatusText.Text = "Web UI llama.cpp: некорректный адрес.";
            MessageBox.Show(
                error,
                "Адрес Web UI llama.cpp",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        await SaveSettingsAsync(showWarning: true);
        UpdateLlamaWebUiAutoHint();
        StatusText.Text = $"Адрес Web UI llama.cpp сохранён: {GetLlamaWebUiUrlForDisplay()}";

        if (_isLlamaWebChatActive)
            await LoadLlamaWebUiAsync();
    }

    private async void LlamaWebUiResetButton_Click(object sender, RoutedEventArgs e)
    {
        _settings.LlamaWebUiUrl = string.Empty;
        LlamaWebUiUrlTextBox.Text = string.Empty;
        UpdateLlamaWebUiAutoHint();

        await SaveSettingsAsync(showWarning: true);
        StatusText.Text = $"Адрес Web UI llama.cpp: автоматически ({GetLlamaWebUiUrlForDisplay()}).";

        if (_isLlamaWebChatActive)
            await LoadLlamaWebUiAsync();
    }

    private bool TryApplyLlamaWebUiUrlFromField(out string error)
    {
        error = string.Empty;
        string rawUrl = LlamaWebUiUrlTextBox.Text.Trim();

        if (rawUrl.Length == 0)
        {
            // Пустое поле — автоматический адрес http://Host:Port/.
            _settings.LlamaWebUiUrl = string.Empty;
            return true;
        }

        if (TryParseHttpUrl(rawUrl, out Uri? parsedAddress) && parsedAddress is not null)
        {
            _settings.LlamaWebUiUrl = parsedAddress.AbsoluteUri;
            LlamaWebUiUrlTextBox.Text = parsedAddress.AbsoluteUri;
            return true;
        }

        error = "Укажите полный адрес Web UI, начинающийся с http:// или https://. " +
                "Например: http://127.0.0.1:8080/";
        return false;
    }

    private void UpdateLlamaWebUiAutoHint()
    {
        if (LlamaWebUiAutoHintText is null || HostTextBox is null || PortTextBox is null)
            return;

        LlamaWebUiAutoHintText.Text = TryGetLlamaServerAddress(out Uri? autoAddress) &&
                                      autoAddress is not null
            ? $"авто: {autoAddress.AbsoluteUri}"
            : "авто: проверьте Host и Port";
    }

    private string GetLlamaWebUiUrlForDisplay()
    {
        if (!string.IsNullOrWhiteSpace(_settings.LlamaWebUiUrl))
            return _settings.LlamaWebUiUrl;

        return TryGetLlamaServerAddress(out Uri? serverAddress) && serverAddress is not null
            ? serverAddress.AbsoluteUri
            : string.Empty;
    }

    private bool TryResolveLlamaWebUiAddress(out Uri? address)
    {
        if (!string.IsNullOrWhiteSpace(_settings.LlamaWebUiUrl))
        {
            if (TryParseHttpUrl(_settings.LlamaWebUiUrl, out address))
                return true;

            address = null;
            return false;
        }

        return TryGetLlamaServerAddress(out address);
    }

    private static bool TryParseHttpUrl(string? value, out Uri? address)
    {
        address = null;

        string candidate = value?.Trim() ?? string.Empty;
        if (candidate.Length == 0)
            return false;

        if (!Uri.TryCreate(candidate, UriKind.Absolute, out Uri? uri))
            return false;

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(uri.Host))
            return false;

        address = uri;
        return true;
    }

    private enum LlamaWebUiProbeResult
    {
        Ready,
        Retry,
        Unavailable
    }

    private async Task LoadLlamaWebUiAsync()
    {
        if (!_isLlamaWebChatActive)
            return;

        _llamaWebChatLoadVersion++;
        CancelLlamaWebChatLoading();

        int loadVersion = _llamaWebChatLoadVersion;
        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(
            _windowClosingCancellation.Token);
        _llamaWebChatCancellation = cancellation;
        CancellationToken cancellationToken = cancellation.Token;

        try
        {
            if (!TryResolveLlamaWebUiAddress(out Uri? serverAddress) || serverAddress is null)
            {
                ShowLlamaWebChatOverlay(
                    "Web UI llama.cpp недоступен",
                    "Не удалось определить адрес Web UI. Проверьте «Адрес Web UI llama.cpp» " +
                    "на вкладке «Подключение» (полный http:// или https://) или Host и Port.");
                StatusText.Text = "Web UI llama.cpp: некорректный адрес.";
                return;
            }

            // Локальный llama-server запущен, но модель ещё может загружаться,
            // а Web UI может отсутствовать по выбранному адресу.
            if (!IsCloudMode && _engine.State == EngineState.Running)
            {
                ShowLlamaWebChatOverlay(
                    "Web UI llama.cpp",
                    $"Ожидание готовности llama-server: {serverAddress}");
                StatusText.Text = "Ожидание готовности llama-server для Web UI...";

                LlamaWebUiProbeResult probeResult = await WaitForLlamaServerReadyAsync(
                    serverAddress,
                    loadVersion,
                    cancellationToken);
                if (!IsCurrentLlamaWebChatLoad(loadVersion, cancellationToken))
                    return;

                if (probeResult == LlamaWebUiProbeResult.Unavailable)
                {
                    ShowLlamaWebChatOverlay(
                        "Web UI llama.cpp недоступен",
                        $"llama-server запущен, но Web UI по адресу {serverAddress} недоступен. " +
                        "Если модель запущена без встроенного Web UI или он находится по другому адресу, " +
                        "укажите нужный адрес в поле «Адрес Web UI llama.cpp» на вкладке " +
                        "«Подключение» и нажмите «Применить».");
                    StatusText.Text = "Web UI llama.cpp: по указанному адресу Web UI не найден.";
                    return;
                }

                if (probeResult != LlamaWebUiProbeResult.Ready)
                {
                    ShowLlamaWebChatOverlay(
                        "Web UI llama.cpp недоступен",
                        $"llama-server не ответил по адресу {serverAddress} за отведённое время. " +
                        "Проверьте журнал llama-server, «Адрес Web UI llama.cpp» на вкладке " +
                        "«Подключение» и нажмите «Повторить».");
                    StatusText.Text = "Web UI llama.cpp: llama-server не ответил.";
                    return;
                }
            }
            else
            {
                // Движок запущен вне LAP (или режим Cloud): одной быстрой проверки
                // достаточно, чтобы отличить «сервер ответил, но Web UI нет» от недоступного сервера.
                LlamaWebUiProbeResult quickProbe = await ProbeLlamaWebUiOnceAsync(
                    serverAddress,
                    cancellationToken);
                if (!IsCurrentLlamaWebChatLoad(loadVersion, cancellationToken))
                    return;

                if (quickProbe == LlamaWebUiProbeResult.Unavailable)
                {
                    ShowLlamaWebChatOverlay(
                        "Web UI llama.cpp недоступен",
                        $"Сервер по адресу {serverAddress} отвечает, но Web UI там нет. " +
                        "Укажите правильный адрес в поле «Адрес Web UI llama.cpp» на вкладке " +
                        "«Подключение» и нажмите «Применить» (например, другой порт или путь).");
                    StatusText.Text = "Web UI llama.cpp: по указанному адресу Web UI не найден.";
                    return;
                }
            }

            // WebView2 должен быть видим во время инициализации и навигации.
            LlamaWebChatOverlay.Visibility = Visibility.Collapsed;
            LlamaWebView.Visibility = Visibility.Visible;
            StatusText.Text = $"Загрузка Web UI llama.cpp: {serverAddress}";

            try
            {
                await EnsureLlamaWebViewInitializedAsync();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _llamaWebViewInitializationTask = null;
                if (!IsCurrentLlamaWebChatLoad(loadVersion, cancellationToken))
                    return;

                App.Logger?.Error("Не удалось инициализировать WebView2 для Web UI llama.cpp.", ex);
                ShowLlamaWebChatOverlay(
                    "Web UI llama.cpp недоступен",
                    "Не удалось запустить встроенный браузер WebView2. " +
                    "Проверьте, что установлен Microsoft Edge WebView2 Runtime.\n\n" + ex.Message);
                StatusText.Text = "Web UI llama.cpp недоступен: ошибка WebView2.";
                return;
            }

            if (!IsCurrentLlamaWebChatLoad(loadVersion, cancellationToken))
                return;

            bool isLoaded = await NavigateLlamaWebViewAsync(serverAddress, cancellationToken);
            if (!IsCurrentLlamaWebChatLoad(loadVersion, cancellationToken))
                return;

            if (isLoaded)
            {
                LlamaWebChatOverlay.Visibility = Visibility.Collapsed;
                LlamaWebView.Visibility = Visibility.Visible;
                StatusText.Text = $"Web UI llama.cpp открыт: {serverAddress}";
                return;
            }

            ShowLlamaWebChatOverlay(
                "Web UI llama.cpp недоступен",
                $"Не удалось открыть {serverAddress}.\n" +
                "Убедитесь, что llama-server запущен и Web UI доступен по этому адресу. " +
                "Если Web UI находится по другому адресу, измените «Адрес Web UI llama.cpp» " +
                "на вкладке «Подключение», нажмите «Применить» или нажмите «Повторить».");
            StatusText.Text = "Не удалось открыть Web UI llama.cpp.";
        }
        catch (OperationCanceledException)
        {
            // Переключение обратно на чат LAP, остановка движка или закрытие окна.
        }
        catch (Exception ex)
        {
            App.Logger?.Error("Ошибка Web UI llama.cpp.", ex);
            if (IsCurrentLlamaWebChatLoad(loadVersion, cancellationToken))
            {
                ShowLlamaWebChatOverlay(
                    "Web UI llama.cpp недоступен",
                    "Ошибка Web UI llama.cpp:\n\n" + ex.Message);
                StatusText.Text = "Ошибка Web UI llama.cpp.";
            }
        }
        finally
        {
            if (ReferenceEquals(_llamaWebChatCancellation, cancellation))
                _llamaWebChatCancellation = null;
            cancellation.Dispose();
        }
    }

    private bool IsCurrentLlamaWebChatLoad(int loadVersion, CancellationToken cancellationToken)
    {
        return _isLlamaWebChatActive &&
               !cancellationToken.IsCancellationRequested &&
               loadVersion == _llamaWebChatLoadVersion;
    }

    private void CancelLlamaWebChatLoading()
    {
        CancellationTokenSource? cancellation = _llamaWebChatCancellation;
        _llamaWebChatCancellation = null;

        if (cancellation is null)
            return;

        try
        {
            cancellation.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Загрузка уже завершена.
        }
    }

    private void ShowLlamaWebChatOverlay(string title, string message)
    {
        LlamaWebView.Visibility = Visibility.Collapsed;
        LlamaWebChatOverlayTitle.Text = title;
        LlamaWebChatOverlayText.Text = message;
        LlamaWebChatOverlay.Visibility = Visibility.Visible;
    }

    private bool TryGetLlamaServerAddress(out Uri? serverAddress)
    {
        serverAddress = null;

        string host = HostTextBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(host))
            return false;

        if (!int.TryParse(
                PortTextBox.Text,
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out int port) ||
            port is < 1 or > 65535)
        {
            return false;
        }

        try
        {
            serverAddress = new UriBuilder(Uri.UriSchemeHttp, host, port).Uri;
            return true;
        }
        catch (Exception ex) when (ex is UriFormatException or ArgumentException)
        {
            return false;
        }
    }

    private async Task<LlamaWebUiProbeResult> ProbeLlamaWebUiOnceAsync(
        Uri serverAddress,
        CancellationToken cancellationToken)
    {
        using var probeCancellation =
            CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        probeCancellation.CancelAfter(TimeSpan.FromSeconds(3));

        try
        {
            // Встроенный Web UI llama.cpp отдаёт страницу только с gzip-кодировкой
            // (иначе отвечает 415 "gzip is not supported by this browser").
            // WebView2 присылает браузерные заголовки сам, поэтому проверяем так же.
            using var request = new HttpRequestMessage(HttpMethod.Get, serverAddress);
            request.Headers.Accept.ParseAdd("text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
            request.Headers.AcceptEncoding.ParseAdd("gzip");

            using HttpResponseMessage response = await _httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                probeCancellation.Token);

            if (response.IsSuccessStatusCode)
                return LlamaWebUiProbeResult.Ready;

            int statusCode = (int)response.StatusCode;
            if (statusCode == 415)
            {
                // Сервер ответил 415 на неподходящие заголовки проверки — не повод
                // считать, что Web UI нет: пусть WebView2 откроет страницу сам.
                return LlamaWebUiProbeResult.Ready;
            }

            if (statusCode is >= 400 and < 500 and not 408 and not 429)
            {
                // Сервер ответил, но Web UI по этому адресу нет (например, 404).
                return LlamaWebUiProbeResult.Unavailable;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Тайм-аут одной проверки.
        }
        catch (HttpRequestException)
        {
        }
        catch (IOException)
        {
        }
        catch (ObjectDisposedException)
        {
        }

        return LlamaWebUiProbeResult.Retry;
    }

    private async Task<LlamaWebUiProbeResult> WaitForLlamaServerReadyAsync(
        Uri serverAddress,
        int loadVersion,
        CancellationToken cancellationToken)
    {
        DateTime deadline = DateTime.UtcNow + ApiConnectionTimeout;

        while (DateTime.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!_isLlamaWebChatActive || loadVersion != _llamaWebChatLoadVersion)
                return LlamaWebUiProbeResult.Retry;

            if (!IsCloudMode && _engine.State != EngineState.Running)
                return LlamaWebUiProbeResult.Retry;

            LlamaWebUiProbeResult result = await ProbeLlamaWebUiOnceAsync(
                serverAddress,
                cancellationToken);
            if (result != LlamaWebUiProbeResult.Retry)
                return result;

            await Task.Delay(ApiConnectionRetryDelay, cancellationToken);
        }

        return LlamaWebUiProbeResult.Retry;
    }

    private Task EnsureLlamaWebViewInitializedAsync()
    {
        if (LlamaWebView.CoreWebView2 is not null)
            return Task.CompletedTask;

        _llamaWebViewInitializationTask ??= InitializeLlamaWebViewAsync();
        return _llamaWebViewInitializationTask;
    }

    private async Task InitializeLlamaWebViewAsync()
    {
        string userDataFolder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "LAP",
            "WebView2");
        Directory.CreateDirectory(userDataFolder);

        CoreWebView2Environment environment = await CoreWebView2Environment.CreateAsync(
            browserExecutableFolder: null,
            userDataFolder: userDataFolder);

        await LlamaWebView.EnsureCoreWebView2Async(environment);

        CoreWebView2 core = LlamaWebView.CoreWebView2;
        core.Settings.AreDevToolsEnabled = false;
        core.Settings.IsStatusBarEnabled = false;
        core.NewWindowRequested += LlamaWebView_NewWindowRequested;
    }

    private async Task<bool> NavigateLlamaWebViewAsync(
        Uri serverAddress,
        CancellationToken cancellationToken)
    {
        CoreWebView2 core = LlamaWebView.CoreWebView2;
        var completion = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        ulong expectedNavigationId = 0;

        void NavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
        {
            expectedNavigationId = e.NavigationId;
        }

        void NavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
        {
            if (expectedNavigationId != 0 && e.NavigationId == expectedNavigationId)
                completion.TrySetResult(e.IsSuccess);
        }

        core.NavigationStarting += NavigationStarting;
        core.NavigationCompleted += NavigationCompleted;

        using var timeoutCancellation =
            CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCancellation.CancelAfter(TimeSpan.FromSeconds(30));

        try
        {
            using (timeoutCancellation.Token.Register(() => completion.TrySetCanceled()))
            {
                core.Navigate(serverAddress.AbsoluteUri);
                try
                {
                    return await completion.Task;
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    return false;
                }
            }
        }
        finally
        {
            core.NavigationStarting -= NavigationStarting;
            core.NavigationCompleted -= NavigationCompleted;
        }
    }

    private void LlamaWebView_NewWindowRequested(
        object? sender,
        CoreWebView2NewWindowRequestedEventArgs e)
    {
        if (!Uri.TryCreate(e.Uri, UriKind.Absolute, out Uri? target))
            return;

        // Ссылки в пределах того же Web UI открываем в этом же WebView.
        if (TryResolveLlamaWebUiAddress(out Uri? serverAddress) &&
            serverAddress is not null &&
            Uri.Compare(
                target,
                serverAddress,
                UriComponents.SchemeAndServer,
                UriFormat.Unescaped,
                StringComparison.OrdinalIgnoreCase) == 0)
        {
            e.Handled = true;
            LlamaWebView.CoreWebView2?.Navigate(target.AbsoluteUri);
            return;
        }

        // Внешние ссылки открываем в системном браузере.
        if (target.Scheme is "http" or "https")
        {
            e.Handled = true;
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(target.AbsoluteUri)
                {
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                App.Logger?.Error("Не удалось открыть ссылку из Web UI llama.cpp.", ex);
            }
        }
    }

    private void HandleLlamaWebChatEngineStateChanged(EngineState state)
    {
        if (!_isLlamaWebChatActive)
            return;

        if (state == EngineState.Running && !IsCloudMode)
        {
            _ = LoadLlamaWebUiAsync();
            return;
        }

        if (state is EngineState.Stopping or EngineState.Stopped or EngineState.Faulted)
        {
            _llamaWebChatLoadVersion++;
            CancelLlamaWebChatLoading();
            ShowLlamaWebChatOverlay(
                "Web UI llama.cpp недоступен",
                "llama-server остановлен. Запустите его и нажмите «Повторить» " +
                "или вернитесь к встроенному чату LAP.");
            StatusText.Text = "Web UI llama.cpp: llama-server остановлен.";
        }
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        await RefreshConversationsAsync();
        await RefreshCloudApiKeyStatusAsync();
        await RefreshImageHistoryAsync();
        if (IsCloudMode)
            await ConnectCloudApiAsync();
    }

    private async void ConnectionModeComboBox_SelectionChanged(
        object sender,
        System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (!IsInitialized || _restoringConnectionMode)
            return;

        string requestedMode = ConnectionModeComboBox.SelectedValue as string ?? "Local";
        if (!string.Equals(requestedMode, _settings.ConnectionMode, StringComparison.OrdinalIgnoreCase))
            await ApplyConnectionModeAsync(requestedMode);
    }

    private async Task ApplyConnectionModeAsync(string requestedMode)
    {
        if (_generationCancellation is not null ||
            _isSavingUserMessage ||
            _isConversationMutationInProgress ||
            _isLoadingConversation ||
            _isApplyingCloudSettings ||
            _isScanning ||
            _apiConnectionTask is { IsCompleted: false } ||
            _apiConnectionCancellation is not null ||
            _engine.State is EngineState.Starting or EngineState.Stopping)
        {
            RestoreConnectionModeSelection();
            StatusText.Text = "Нельзя менять режим во время генерации, сохранения или подключения. Дождитесь завершения операции.";
            return;
        }

        _isApplyingCloudSettings = true;
        string previousMode = _settings.ConnectionMode;
        bool switchToCloud = string.Equals(requestedMode, "Cloud", StringComparison.OrdinalIgnoreCase);
        try
        {
            if (!IsCloudMode)
                CaptureSettingsFromControls();

            if (switchToCloud && _engine.State == EngineState.Running)
            {
                LocalModelOperationResult stopResult = await _localModelCoordinator.StopLocalEngineAsync();
                if (stopResult.Outcome == LocalModelOperationOutcome.Failed)
                {
                    throw new InvalidOperationException(
                        stopResult.ErrorMessage ?? "Не удалось остановить llama-server.");
                }

                ClearEngineSession();
            }

            ClearApiConnection();
            _settings.ConnectionMode = switchToCloud ? "Cloud" : "Local";
            await _configurationService.SaveAsync(_settings);
            ApplyConnectionModeUi();

            if (switchToCloud)
                await ConnectCloudApiAsync();
            else
                StatusText.Text = "Режим Local выбран. Локальный движок можно запустить обычным способом.";
        }
        catch (Exception ex)
        {
            _settings.ConnectionMode = previousMode;
            RestoreConnectionModeSelection();
            ApplyConnectionModeUi();
            StatusText.Text = "Не удалось сохранить или применить режим.";
            MessageBox.Show(ex.Message, "Настройки режима", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _isApplyingCloudSettings = false;
            UpdateEngineControls(_engine.State);
        }
    }

    private void RestoreConnectionModeSelection()
    {
        _restoringConnectionMode = true;
        ConnectionModeComboBox.SelectedValue = IsCloudMode ? "Cloud" : "Local";
        _restoringConnectionMode = false;
    }

    private void ApplyConnectionModeUi()
    {
        bool cloud = IsCloudMode;
        LocalSettingsPanel.Visibility = cloud ? Visibility.Collapsed : Visibility.Visible;
        CloudSettingsPanel.Visibility = cloud ? Visibility.Visible : Visibility.Collapsed;
        UpdateEngineControls(_engine.State);
    }

    private async Task RefreshCloudApiKeyStatusAsync()
    {
        try
        {
            bool hasKey = !string.IsNullOrEmpty(
                await _apiKeyStore.LoadAsync(_windowClosingCancellation.Token));
            _hasSavedCloudApiKey = hasKey;
            CloudApiKeyStatusText.Text = hasKey ? "Ключ сохранён" : "Ключ не сохранён";
            DeleteCloudApiKeyButton.IsEnabled = hasKey;
        }
        catch (OperationCanceledException) when (_windowClosingCancellation.IsCancellationRequested)
        {
        }
        catch
        {
            _hasSavedCloudApiKey = false;
            CloudApiKeyStatusText.Text = "Ошибка чтения ключа";
            DeleteCloudApiKeyButton.IsEnabled = false;
        }
    }

    private async void SaveCloudSettingsButton_Click(object sender, RoutedEventArgs e)
    {
        if (_generationCancellation is not null || _isSavingUserMessage ||
            _isConversationMutationInProgress || _isLoadingConversation ||
            _isScanning || _apiConnectionTask is { IsCompleted: false } || _isApplyingCloudSettings)
        {
            CloudStatusText.Text = "Сохранение заблокировано: дождитесь завершения текущей операции.";
            return;
        }

        string baseUrl = CloudBaseUrlTextBox.Text.Trim();
        string modelId = CloudModelIdTextBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(modelId) ||
            !int.TryParse(CloudContextWindowTextBox.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int contextTokens) ||
            !int.TryParse(CloudMaxOutputTextBox.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int maxOutputTokens) ||
            contextTokens <= 0 || maxOutputTokens <= 0 ||
            (long)maxOutputTokens + _settings.CloudSafetyMarginTokens >= contextTokens)
        {
            CloudStatusText.Text = "Ошибка конфигурации: проверьте Base URL, Model ID и лимиты токенов.";
            return;
        }

        try
        {
            _ = OpenAiCompatibleCloudApiClient.NormalizeApiRoot(baseUrl);
        }
        catch (Exception ex) when (ex is ArgumentException or UriFormatException)
        {
            CloudStatusText.Text = "Ошибка конфигурации: Base URL должен быть корректным абсолютным URL.";
            return;
        }

        _isApplyingCloudSettings = true;
        SaveCloudSettingsButton.IsEnabled = false;
        DeleteCloudApiKeyButton.IsEnabled = false;
        try
        {
            string newApiKey = CloudApiKeyPasswordBox.Password;
            if (!string.IsNullOrWhiteSpace(newApiKey))
            {
                await _apiKeyStore.SaveAsync(newApiKey, _windowClosingCancellation.Token);
            }

            _settings.CloudBaseUrl = baseUrl;
            _settings.CloudModelId = modelId;
            _settings.CloudContextWindowTokens = contextTokens;
            _settings.CloudMaxOutputTokens = maxOutputTokens;
            await _configurationService.SaveAsync(_settings);
            CloudApiKeyPasswordBox.Clear();
            CloudStatusText.Text = "Настройки сохранены.";
            await RefreshCloudApiKeyStatusAsync();

            if (IsCloudMode)
                await ConnectCloudApiAsync();
            else
                CloudStatusText.Text += " Облачный клиент будет подготовлен при выборе Cloud.";
        }
        catch (OperationCanceledException) when (_windowClosingCancellation.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            CloudStatusText.Text = "Не удалось сохранить или применить Cloud-настройки.";
            MessageBox.Show(ex.Message, "Cloud-настройки", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _isApplyingCloudSettings = false;
            SaveCloudSettingsButton.IsEnabled = true;
            await RefreshCloudApiKeyStatusAsync();
            UpdateEngineControls(_engine.State);
        }
    }

    private async void DeleteCloudApiKeyButton_Click(object sender, RoutedEventArgs e)
    {
        if (_generationCancellation is not null || _isSavingUserMessage ||
            _isConversationMutationInProgress || _isLoadingConversation ||
            _isScanning || _apiConnectionTask is { IsCompleted: false } || _isApplyingCloudSettings)
        {
            CloudStatusText.Text = "Удаление ключа заблокировано: дождитесь завершения текущей операции.";
            return;
        }

        try
        {
            await _apiKeyStore.DeleteAsync(_windowClosingCancellation.Token);
            CloudApiKeyPasswordBox.Clear();
            await RefreshCloudApiKeyStatusAsync();
            if (IsCloudMode)
                ClearApiConnection();
            _hasSavedCloudApiKey = false;
            CloudStatusText.Text = "API Key удалён. Для Cloud потребуется сохранить новый ключ.";
            UpdateEngineControls(_engine.State);
        }
        catch (Exception ex)
        {
            CloudStatusText.Text = "Не удалось удалить API Key.";
            MessageBox.Show(ex.Message, "Cloud API Key", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async Task RefreshConversationsAsync(Guid? selectConversationId = null)
    {
        try
        {
            _conversations = await _conversationRepository.GetConversationsAsync(_windowClosingCancellation.Token);
            ApplyConversationFilter(selectConversationId);
        }
        catch (OperationCanceledException) when (_windowClosingCancellation.IsCancellationRequested)
        {
            // Closing the window cancels pending repository operations.
        }
        catch (Exception ex)
        {
            ShowConversationStorageError("Не удалось загрузить список разговоров", ex);
        }
    }

    /// <summary>Применяет поиск по названию к списку разговоров и восстанавливает выбор.</summary>
    private void ApplyConversationFilter(Guid? selectConversationId = null)
    {
        string query = ConversationsSearchTextBox?.Text?.Trim() ?? string.Empty;
        List<Conversation> items = query.Length == 0
            ? _conversations.ToList()
            : _conversations
                .Where(conversation => conversation.Title.Contains(query, StringComparison.CurrentCultureIgnoreCase))
                .ToList();

        _isChangingConversationSelection = true;
        try
        {
            ConversationsList.ItemsSource = items;
            ConversationsList.SelectedItem = selectConversationId is { } id
                ? items.FirstOrDefault(conversation => conversation.Id == id)
                : null;
        }
        finally
        {
            _isChangingConversationSelection = false;
        }

        UpdateConversationActionAvailability();
    }

    private void ConversationsSearchTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (ConversationsList is null || ConversationsSearchTextBox is null)
            return;
        ApplyConversationFilter(_selectedConversationId);
    }

    private async void RenameConversationButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isConversationMutationInProgress || _isLoadingConversation)
            return;

        Conversation? conversation = ConversationsList.SelectedItem as Conversation ??
            _conversations.FirstOrDefault(item => item.Id == _selectedConversationId);
        if (conversation is null)
        {
            StatusText.Text = "Сначала выберите разговор.";
            return;
        }

        string? newTitle = TextInputDialog.Show(
            this,
            "Переименовать разговор",
            "Новое название разговора:",
            conversation.Title);
        if (string.IsNullOrWhiteSpace(newTitle) ||
            string.Equals(newTitle, conversation.Title, StringComparison.Ordinal))
        {
            return;
        }

        newTitle = newTitle.Length > 120 ? newTitle[..120].TrimEnd() : newTitle;
        try
        {
            bool updated = await _conversationRepository.UpdateConversationTitleAsync(
                conversation.Id,
                newTitle,
                _windowClosingCancellation.Token);
            if (!updated)
            {
                StatusText.Text = "Разговор больше не существует.";
                await RefreshConversationsAsync();
                return;
            }

            await RefreshConversationsAsync(_selectedConversationId);
            if (_selectedConversationId == conversation.Id)
                SelectedConversationText.Text = newTitle;
            StatusText.Text = "Разговор переименован.";
        }
        catch (OperationCanceledException) when (_windowClosingCancellation.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            ShowConversationStorageError("Не удалось переименовать разговор", ex);
        }
    }

    private async void ExportConversationButton_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedConversationId is not { } conversationId || _chatHistory.Count == 0)
        {
            StatusText.Text = "Нет сообщений для экспорта.";
            return;
        }

        string title = _conversations.FirstOrDefault(item => item.Id == conversationId)?.Title
            ?? "Разговор";
        var dialog = new SaveFileDialog
        {
            Title = "Экспорт разговора",
            Filter = "Markdown (*.md)|*.md|Текст (*.txt)|*.txt",
            FileName = SanitizeFileName(title) + ".md"
        };
        if (dialog.ShowDialog(this) != true || string.IsNullOrWhiteSpace(dialog.FileName))
            return;

        try
        {
            var builder = new StringBuilder();
            builder.Append("# ").AppendLine(title).AppendLine();
            foreach (ChatMessage message in _chatHistory)
            {
                string role = message.Role switch
                {
                    ChatRole.User => "Пользователь",
                    ChatRole.Assistant => "Модель",
                    ChatRole.System => "Система",
                    _ => "Сообщение"
                };
                builder.Append("## ").AppendLine(role);
                builder.AppendLine(message.Content);
                if (message.Attachments is { Count: > 0 } attachments)
                {
                    foreach (ChatMessageAttachmentDraft attachment in attachments)
                        builder.Append("- Вложение: ").AppendLine(attachment.FilePath);
                }

                builder.AppendLine();
            }

            await File.WriteAllTextAsync(
                dialog.FileName,
                builder.ToString(),
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                _windowClosingCancellation.Token);
            StatusText.Text = $"Разговор экспортирован: {dialog.FileName}";
        }
        catch (OperationCanceledException) when (_windowClosingCancellation.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (
            ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            MessageBox.Show(
                $"Не удалось экспортировать разговор:\n{ex.Message}",
                "Экспорт разговора",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    private static string SanitizeFileName(string value)
    {
        char[] invalid = Path.GetInvalidFileNameChars();
        var builder = new StringBuilder(value.Length);
        foreach (char character in value)
            builder.Append(invalid.Contains(character) ? '_' : character);
        string result = builder.ToString().Trim().TrimEnd('.');
        if (result.Length == 0)
            return "Разговор";
        return result.Length > 80 ? result[..80] : result;
    }

    /// <summary>Первый запрос в новом разговоре даёт короткое название в стиле ChatGPT.</summary>
    private async Task TryAutoTitleConversationAsync(Guid conversationId, string firstUserContent)
    {
        if (_chatHistory.Count != 1)
            return;
        Conversation? conversation = _conversations.FirstOrDefault(item => item.Id == conversationId);
        if (conversation is null ||
            !conversation.Title.StartsWith("Разговор ", StringComparison.Ordinal))
        {
            return;
        }

        string line = firstUserContent.Replace('\r', ' ').Replace('\n', ' ').Trim();
        while (line.Contains("  ", StringComparison.Ordinal))
            line = line.Replace("  ", " ", StringComparison.Ordinal);
        if (line.Length == 0)
            return;

        string title = line.Length > 48 ? line[..48].TrimEnd() + "…" : line;
        try
        {
            bool updated = await _conversationRepository.UpdateConversationTitleAsync(
                conversationId,
                title,
                _windowClosingCancellation.Token);
            if (!updated)
                return;
            await RefreshConversationsAsync(_selectedConversationId);
            if (_selectedConversationId == conversationId)
                SelectedConversationText.Text = title;
        }
        catch (OperationCanceledException) when (_windowClosingCancellation.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            App.Logger?.Warning($"Не удалось автоматически назвать разговор: {ex.Message}");
        }
    }

    private Task RefreshImageHistoryAsync()
    {
        // История генераций убрана из интерфейса.
        return Task.CompletedTask;
    }

    private async void NewConversationButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isConversationMutationInProgress || _isLoadingConversation)
            return;

        if (_generationCancellation is not null || _isSavingUserMessage)
            return;

        if (!await PromptSaveBeforeLeavingAsync())
            return;

        string title = $"Разговор {DateTime.Now:dd.MM.yyyy HH:mm}";
        _isConversationMutationInProgress = true;
        UpdateConversationActionAvailability();
        try
        {
            Conversation conversation = await _conversationRepository.CreateConversationAsync(
                title,
                _windowClosingCancellation.Token);
            ReleaseAgentConversationState(conversation.Id);
            await RefreshConversationsAsync(conversation.Id);
            await LoadConversationAsync(conversation.Id);
        }
        catch (OperationCanceledException) when (_windowClosingCancellation.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            ShowConversationStorageError("Не удалось создать разговор", ex);
        }
        finally
        {
            _isConversationMutationInProgress = false;
            UpdateConversationActionAvailability();
        }
    }

    private async void ConversationsList_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_isChangingConversationSelection || ConversationsList.SelectedItem is not Conversation conversation)
            return;

        if (_generationCancellation is not null || _isSavingUserMessage)
        {
            RestoreSelectedConversationItem();
            StatusText.Text = "Дождитесь завершения генерации и сохранения ответа перед переключением.";
            return;
        }

        if (!await PromptSaveBeforeLeavingAsync())
        {
            RestoreSelectedConversationItem();
            return;
        }

        await LoadConversationAsync(conversation.Id);
    }

    private async Task LoadConversationAsync(Guid conversationId)
    {
        if (_isLoadingConversation)
            return;

        _isLoadingConversation = true;
        UpdateConversationActionAvailability();
        int loadVersion = ++_conversationLoadVersion;
        try
        {
            ConversationWithMessages? stored = await _conversationRepository.GetConversationAsync(
                conversationId,
                _windowClosingCancellation.Token);
            if (loadVersion != _conversationLoadVersion)
                return;
            if (stored is null)
            {
                ReleaseAgentConversationState(conversationId);
                await RefreshConversationsAsync();
                ShowHomePage();
                StatusText.Text = "Разговор больше не существует.";
                return;
            }

            _selectedConversationId = conversationId;
            _editingUserMessageIndex = null;
            _editMessageTextBox = null;
            _hasUnsavedConversationChanges = false;
            _persistedMessageCount = stored.Messages.Count;
            _chatHistory.Clear();
            _generationStats.Clear();
            _chatHistory.AddRange(stored.Messages.Select(message => message.ToChatMessage()));
            await RestoreAgentHistoryAsync(conversationId, _chatHistory, _windowClosingCancellation.Token);
            if (loadVersion != _conversationLoadVersion)
                return;
            SelectedConversationText.Text = stored.Conversation.Title;
            RenderChatHistory();
            UpdateConversationActionAvailability();
            StatusText.Text = "Загружена история разговора.";
            UpdateAgentContextUsage();
        }
        catch (OperationCanceledException) when (_windowClosingCancellation.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (loadVersion != _conversationLoadVersion)
                return;
            ShowConversationStorageError("Не удалось загрузить историю разговора", ex);
            RestoreSelectedConversationItem();
        }
        finally
        {
            _isLoadingConversation = false;
            UpdateConversationActionAvailability();
        }
    }

    private async void DeleteConversationButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isConversationMutationInProgress || _isLoadingConversation)
            return;

        if (ConversationsList.SelectedItem is not Conversation conversation)
            return;
        if (_generationCancellation is not null || _isSavingUserMessage)
        {
            StatusText.Text = "Дождитесь завершения генерации и сохранения ответа перед удалением.";
            return;
        }
        MessageBoxResult confirmation = MessageBox.Show(
            _hasUnsavedConversationChanges && _selectedConversationId == conversation.Id
                ? $"Удалить разговор «{conversation.Title}» вместе с его несохранёнными сообщениями?"
                : $"Удалить разговор «{conversation.Title}» и его историю?",
            "Удаление разговора",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (confirmation != MessageBoxResult.Yes)
            return;

        _isConversationMutationInProgress = true;
        UpdateConversationActionAvailability();
        try
        {
            bool deleted = await _conversationRepository.DeleteConversationAsync(
                conversation.Id,
                _windowClosingCancellation.Token);
            ReleaseAgentConversationState(conversation.Id);
            if (!deleted)
            {
                await RefreshConversationsAsync();
                if (_selectedConversationId == conversation.Id)
                    ShowHomePage();
                StatusText.Text = "Разговор уже был удалён.";
                return;
            }

            bool deletedActiveConversation = _selectedConversationId == conversation.Id;
            await RefreshConversationsAsync(deletedActiveConversation ? null : _selectedConversationId);
            if (deletedActiveConversation)
                ShowHomePage();
            StatusText.Text = "Разговор удалён.";
        }
        catch (OperationCanceledException) when (_windowClosingCancellation.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            ShowConversationStorageError("Не удалось удалить разговор", ex);
        }
        finally
        {
            _isConversationMutationInProgress = false;
            UpdateConversationActionAvailability();
        }
    }

    private async void HomeButton_Click(object sender, RoutedEventArgs e)
    {
        if (_generationCancellation is not null || _isSavingUserMessage)
        {
            StatusText.Text = "Дождитесь завершения генерации и сохранения ответа перед выходом из разговора.";
            return;
        }
        if (!await PromptSaveBeforeLeavingAsync())
            return;

        ShowHomePage();
    }

    private void ShowHomePage()
    {
        _conversationLoadVersion++;
        _selectedConversationId = null;
        _editingUserMessageIndex = null;
        _editMessageTextBox = null;
        _hasUnsavedConversationChanges = false;
        _persistedMessageCount = 0;
        _chatHistory.Clear();
        _generationStats.Clear();
        ResetChatHistoryView();
        ChatInputTextBox.Clear();
        ChatInputTextBox.IsEnabled = false;
        _isChangingConversationSelection = true;
        ConversationsList.SelectedItem = null;
        _isChangingConversationSelection = false;
        SelectedConversationText.Text = "Домашняя страница — разговор не выбран";
        DeleteConversationButton.IsEnabled = false;
        SendMessageButton.IsEnabled = false;
        AppendChatNotice("Выберите разговор или создайте новый.\n");
        UpdateConversationActionAvailability();
        UpdateAgentContextUsage();
    }

    private void RestoreSelectedConversationItem()
    {
        _isChangingConversationSelection = true;
        try
        {
            ConversationsList.SelectedItem = ConversationsList.Items
                .OfType<Conversation>()
                .FirstOrDefault(item => item.Id == _selectedConversationId);
        }
        finally
        {
            _isChangingConversationSelection = false;
        }
    }

    private void UpdateConversationActionAvailability()
    {
        bool hasConversation = _selectedConversationId is not null && !_isLoadingConversation;
        bool isEditingMessage = _editingUserMessageIndex is not null;
        ChatInputTextBox.IsEnabled = hasConversation && !isEditingMessage;
        ConversationsList.IsEnabled = !_isLoadingConversation && !_isConversationMutationInProgress;
        NewConversationButton.IsEnabled = !_isLoadingConversation && !_isConversationMutationInProgress;
        HomeButton.IsEnabled = !_isLoadingConversation && !_isConversationMutationInProgress;
        DeleteConversationButton.IsEnabled = hasConversation && !_isConversationMutationInProgress &&
            ConversationsList.SelectedItem is not null;
        RenameConversationButton.IsEnabled = ConversationsList.SelectedItem is not null &&
            !_isConversationMutationInProgress && !_isLoadingConversation;
        ExportConversationButton.IsEnabled = hasConversation &&
            _chatHistory.Count > 0 && !_isConversationMutationInProgress;
        SendMessageButton.IsEnabled = hasConversation &&
            !isEditingMessage &&
            !_isConversationMutationInProgress &&
            (_generationCancellation is not null ||
             IsInferenceReady);
    }

    private async Task<bool> PromptSaveBeforeLeavingAsync()
    {
        if (!_hasUnsavedConversationChanges || _selectedConversationId is null)
            return true;

        MessageBoxResult choice = MessageBox.Show(
            "Сохранить новые сообщения этого разговора перед выходом?",
            "Сохранение разговора",
            MessageBoxButton.YesNoCancel,
            MessageBoxImage.Question,
            MessageBoxResult.Yes);

        if (choice == MessageBoxResult.Cancel)
            return false;
        if (choice == MessageBoxResult.No)
        {
            DiscardUnsavedMessages();
            return true;
        }

        return await PersistPendingMessagesAsync();
    }

    private async Task<bool> PersistPendingMessagesAsync()
    {
        if (_selectedConversationId is null)
            return false;

        try
        {
            while (_persistedMessageCount < _chatHistory.Count)
            {
                int index = _persistedMessageCount;
                ChatMessage message = _chatHistory[index];

                // Текущий ответ ещё не готов: его сохраняет завершение генерации.
                if (message.GenerationStatus == AssistantGenerationStatus.InProgress)
                    break;

                AssistantGenerationStatus? status = message.Role == ChatRole.Assistant
                    ? message.GenerationStatus ?? AssistantGenerationStatus.Complete
                    : null;

                StoredChatMessage saved = await _conversationRepository.AddMessageAsync(
                    _selectedConversationId.Value,
                    message.Role,
                    message.Content,
                    status,
                    message.Attachments,
                    cancellationToken: _windowClosingCancellation.Token);

                _chatHistory[index] = message with
                {
                    Id = saved.Id,
                    SequenceNumber = saved.SequenceNumber,
                    CreatedAt = saved.CreatedAt
                };

                _persistedMessageCount++;
            }

            // Текущий ответ может ещё генерироваться: его сохранит завершение.
            _hasUnsavedConversationChanges = _persistedMessageCount < _chatHistory.Count;
            StatusText.Text = _hasUnsavedConversationChanges
                ? "Текущий ответ ещё генерируется и будет сохранён после завершения."
                : "История разговора сохранена.";
            return true;
        }
        catch (OperationCanceledException) when (_windowClosingCancellation.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex)
        {
            ShowConversationStorageError("Не удалось сохранить историю разговора", ex);
            return false;
        }
    }

    private void DiscardUnsavedMessages()
    {
        if (_persistedMessageCount < 0 || _persistedMessageCount > _chatHistory.Count)
            _persistedMessageCount = 0;

        if (_chatHistory.Count > _persistedMessageCount)
            _chatHistory.RemoveRange(_persistedMessageCount, _chatHistory.Count - _persistedMessageCount);

        _hasUnsavedConversationChanges = false;
        RenderChatHistory();
    }

    private static string FormatChatMessage(ChatMessage message)
    {
        // Tool-шаг Agent уже содержит название, статус, аргументы и результат.
        if (message.Kind == ChatContentKind.ToolResult)
            return message.Content + "\n\n";

        // Пока ответа нет, сообщение показывает стадию подготовки контекста.
        string content = message.GenerationStatus == AssistantGenerationStatus.InProgress &&
            message.Content.Length == 0
            ? "Подготовка контекста..."
            : message.Content;

        // Пользователь и модель не подписываются: их различает оформление
        // (карточка запроса и обычный ответ).
        return message.Role == ChatRole.System
            ? $"[СИСТЕМА]\n{content}\n\n"
            : content + "\n\n";
    }

    private static string? FormatRoleLabel(ChatMessage message) =>
        message.Role == ChatRole.System ? "СИСТЕМА" : null;

    private static void ShowConversationStorageError(string action, Exception exception)
    {
        // Диалог показывает только текст: без записи в лог причину ошибки не восстановить.
        App.Logger?.Error(action + ".", exception);
        MessageBox.Show(
            $"{action}:\n{exception.Message}",
            "Ошибка истории разговоров",
            MessageBoxButton.OK,
            MessageBoxImage.Error);
    }

    private async void ScanButton_Click(
        object sender,
        RoutedEventArgs e)
    {
        if (IsResourceConfigurationLocked)
        {
            if (ModelsList.SelectedItem is ModelDescriptor currentModel &&
                _currentModelResourceInfo is not null &&
                !string.Equals(
                    currentModel.FilePath,
                    _currentModelResourceInfo.FilePath,
                    StringComparison.OrdinalIgnoreCase))
            {
                ModelsList.SelectedItem = ModelsList.Items
                    .OfType<ModelDescriptor>()
                    .FirstOrDefault(candidate => string.Equals(
                        candidate.FilePath,
                        _currentModelResourceInfo.FilePath,
                        StringComparison.OrdinalIgnoreCase));
            }
            return;
        }

        string directory = DirectoryTextBox.Text.Trim();

        if (string.IsNullOrWhiteSpace(directory))
        {
            StatusText.Text = "Укажи путь к папке с моделями.";
            return;
        }

        ScanButton.IsEnabled = false;
        _isScanning = true;
        StatusText.Text = "Сканирование...";
        ModelsList.ItemsSource = null;
        SelectedModelText.Text = "Модель не выбрана";

        try
        {
            IReadOnlyList<ModelDescriptor> models =
                await _modelCatalog.ScanAsync(directory);

            _restoringModelSelection = true;
            try
            {
                ModelsList.ItemsSource = models;

                ModelDescriptor? savedModel = models.FirstOrDefault(model =>
                    string.Equals(
                        model.FilePath,
                        _settings.SelectedModelPath,
                        StringComparison.OrdinalIgnoreCase));

                if (savedModel is not null)
                {
                    ModelsList.SelectedItem = savedModel;
                }
                else
                {
                    _settings.SelectedModelPath = string.Empty;
                    SelectedModelText.Text = "Модель не выбрана";
                }
            }
            finally
            {
                _restoringModelSelection = false;
            }

            StatusText.Text = $"Найдено моделей: {models.Count}";
            if (ModelsList.SelectedItem is ModelDescriptor selectedModel)
            {
                RecalculateResourcePlan(selectedModel);
            }
        }
        catch (Exception ex)
        {
            StatusText.Text = "Ошибка сканирования.";

            MessageBox.Show(
                ex.Message,
                "Ошибка",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        finally
        {
            _isScanning = false;
            UpdateEngineControls(_engine.State);
        }
    }

    private void ModelsList_SelectionChanged(
        object sender,
        System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (IsResourceConfigurationLocked)
        {
            ModelsList.SelectedItem = ModelsList.Items
                .OfType<ModelDescriptor>()
                .FirstOrDefault(model => string.Equals(
                    model.FilePath,
                    _settings.SelectedModelPath,
                    StringComparison.OrdinalIgnoreCase));
            UpdateChatEngineBar(_engine.State);
            return;
        }

        if (ModelsList.SelectedItem is ModelDescriptor model)
        {
            _settings.SelectedModelPath = model.FilePath;
            SelectedModelText.Text =
                $"Выбрана модель: {model.Name}";
            RecalculateResourcePlan(model);
        }
        else
        {
            if (!_restoringModelSelection && ModelsList.ItemsSource is not null)
                _settings.SelectedModelPath = string.Empty;

            SelectedModelText.Text = "Модель не выбрана";
            _currentResourcePlan = null;
            _currentModelResourceInfo = null;
            ResourcePlanText.Text = "Выбери модель, чтобы рассчитать план ресурсов.";
        }

        UpdateChatEngineBar(_engine.State);
    }

    private void BrowseExecutableButton_Click(
        object sender,
        RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Выбери llama-server.exe",
            Filter = "Исполняемые файлы (*.exe)|*.exe|Все файлы (*.*)|*.*",
            CheckFileExists = true
        };

        if (dialog.ShowDialog() == true)
        {
            ExecutablePathTextBox.Text = dialog.FileName;
        }
    }

    private void BrowseStableDiffusionExecutableButton_Click(
        object sender,
        RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Выбери stable-diffusion.cpp (sd-cli.exe или sd.exe)",
            Filter = "Исполняемые файлы (*.exe)|*.exe|Все файлы (*.*)|*.*",
            CheckFileExists = true
        };

        if (dialog.ShowDialog() == true)
        {
            StableDiffusionExecutablePathTextBox.Text = dialog.FileName;
        }
    }

    private void BrowseSdServerExecutableButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Выбери sd-server.exe (сервер stable-diffusion.cpp со встроенным Web UI)",
            Filter = "Исполняемые файлы (*.exe)|*.exe|Все файлы (*.*)|*.*",
            CheckFileExists = true
        };

        if (dialog.ShowDialog() == true)
        {
            SdServerExecutablePathTextBox.Text = dialog.FileName;
        }
    }

    private void BrowseStableDiffusionModelButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Выбери модель stable-diffusion.cpp",
            Filter = "Модели (*.safetensors;*.gguf;*.ckpt;*.pt)|*.safetensors;*.gguf;*.ckpt;*.pt|Все файлы (*.*)|*.*",
            CheckFileExists = true
        };

        if (dialog.ShowDialog() == true)
        {
            StableDiffusionModelTextBox.Text = dialog.FileName;
        }
    }

    private void BrowseImageReferenceButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Выбери исходное изображение для редактирования (-r)",
            Filter = "Изображения (*.png;*.jpg;*.jpeg;*.webp;*.bmp)|*.png;*.jpg;*.jpeg;*.webp;*.bmp|Все файлы (*.*)|*.*",
            CheckFileExists = true
        };

        if (dialog.ShowDialog() == true)
        {
            ImageReferenceImageTextBox.Text = dialog.FileName;
        }
    }

    private bool _syncingStableDiffusionExecutable;

    private void StableDiffusionExecutableTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_syncingStableDiffusionExecutable || StableDiffusionExecutablePathTextBox is null)
            return;

        _syncingStableDiffusionExecutable = true;
        try
        {
            StableDiffusionExecutablePathTextBox.Text = StableDiffusionExecutableTextBox.Text;
        }
        finally
        {
            _syncingStableDiffusionExecutable = false;
        }
    }

    private void StableDiffusionExecutablePathTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_syncingStableDiffusionExecutable || StableDiffusionExecutableTextBox is null)
            return;

        _syncingStableDiffusionExecutable = true;
        try
        {
            StableDiffusionExecutableTextBox.Text = StableDiffusionExecutablePathTextBox.Text;
        }
        finally
        {
            _syncingStableDiffusionExecutable = false;
        }
    }

    private void BrowseStableDiffusionModelsDirectoryButton_Click(
        object sender,
        RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Выбери каталог моделей Stable Diffusion" };
        if (dialog.ShowDialog() == true)
            StableDiffusionModelsDirectoryTextBox.Text = dialog.FolderName;
    }

    private void BrowseImageOutputDirectoryButton_Click(
        object sender,
        RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Выбери каталог для сохранения изображений" };
        if (dialog.ShowDialog() == true)
        {
            ImageOutputDirectoryTextBox.Text = dialog.FolderName;
            ApplyOutputDirectorySettingsFromFields();
            _ = SaveSettingsAsync(showWarning: false);
        }
    }

    private void BrowseAceStepExecutableButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Выбери ace-server.exe",
            Filter = "Программы (*.exe)|*.exe|Все файлы (*.*)|*.*"
        };
        if (dialog.ShowDialog() == true)
            AceStepExecutablePathTextBox.Text = dialog.FileName;
    }

    private void BrowseAceStepModelsDirectoryButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Выбери каталог GGUF-моделей ACE-Step" };
        if (dialog.ShowDialog() == true)
            AceStepModelsDirectoryTextBox.Text = dialog.FolderName;
    }

    private void BrowseMusicOutputDirectoryButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Выбери каталог для сохранения музыки" };
        if (dialog.ShowDialog() == true)
        {
            MusicOutputDirectoryTextBox.Text = dialog.FolderName;
            ApplyOutputDirectorySettingsFromFields();
            _ = SaveSettingsAsync(showWarning: false);
        }
    }

    private async void AgentAutoApproveAllCheckBox_Click(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized)
            return;

        bool autoApprove = AgentAutoApproveAllCheckBox.IsChecked ?? false;
        _settings.AgentAutoApproveAll = autoApprove;
        StatusText.Text = autoApprove
            ? "Agent выполняет действия без запроса подтверждения."
            : "Agent спрашивает подтверждение перед действиями, требующими разрешения.";
        await SaveSettingsAsync(showWarning: true);
    }

    private async void AgentInternetAccessCheckBox_Click(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized)
            return;

        _settings.AgentInternetAccessEnabled = AgentInternetAccessCheckBox.IsChecked ?? true;
        ResetAgentToolCaches();
        UpdateAgentContextUsage();
        StatusText.Text = _settings.AgentInternetAccessEnabled
            ? "Agent: доступ в интернет включён (WebFetch, WebSearch)."
            : "Agent: доступ в интернет выключен.";
        await SaveSettingsAsync(showWarning: true);
    }

    private async void AgentExtendedToolsCheckBox_Click(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized)
            return;

        _settings.AgentExtendedToolsEnabled = AgentExtendedToolsCheckBox.IsChecked ?? true;
        ResetAgentToolCaches();
        UpdateAgentContextUsage();
        StatusText.Text = _settings.AgentExtendedToolsEnabled
            ? "Agent: расширенные инструменты включены."
            : "Agent: расширенные инструменты выключены.";
        await SaveSettingsAsync(showWarning: true);
    }

    private async void AgentComputerControlCheckBox_Click(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized)
            return;

        _settings.AgentComputerControlEnabled = AgentComputerControlCheckBox.IsChecked ?? false;
        ResetAgentToolCaches();
        UpdateAgentContextUsage();
        StatusText.Text = _settings.AgentComputerControlEnabled
            ? "Agent: тестовое управление ПК включено (мышь, клавиатура, программы, скриншоты)."
            : "Agent: тестовое управление ПК выключено.";
        await SaveSettingsAsync(showWarning: true);
    }

    private async void AgentExtraCommandsTextBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized)
            return;

        string normalized = NormalizeExtraPowerShellCommands(AgentExtraCommandsTextBox.Text);
        AgentExtraCommandsTextBox.Text = normalized;
        if (string.Equals(normalized, _settings.AgentExtraPowerShellCommands, StringComparison.Ordinal))
            return;

        _settings.AgentExtraPowerShellCommands = normalized;
        ResetAgentToolCaches();
        UpdateAgentContextUsage();
        StatusText.Text = normalized.Length == 0
            ? "Agent: дополнительных команд PowerShell без подтверждения нет."
            : "Agent: команды PowerShell без подтверждения сохранены.";
        await SaveSettingsAsync(showWarning: true);
    }

    /// <summary>Сбрасывает кеш инструментов, чтобы новые настройки Agent применились сразу.</summary>
    private void ResetAgentToolCaches()
    {
        _agentToolDefinitions = null;
        _agentOrchestrators.Clear();
        _powerShellSessions.Clear();
    }

    private IReadOnlyList<string> GetExtraPowerShellCommands() =>
        GetExtraPowerShellCommands(_settings.AgentExtraPowerShellCommands);

    private static IReadOnlyList<string> GetExtraPowerShellCommands(string? commands)
    {
        return (commands ?? string.Empty)
            .Split(new[] { ',', ';', ' ', '\n', '\r', '\t' },
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(token => token.Length <= 64 &&
                token.All(character => char.IsLetterOrDigit(character) || character is '-' or '_' or '.'))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static string NormalizeExtraPowerShellCommands(string? commands) =>
        string.Join(", ", GetExtraPowerShellCommands(commands));

    private async void StopOtherServerOnStartCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (_restoringStopOtherServerSetting || !IsInitialized)
            return;

        bool stopOtherServer = StopOtherServerOnStartCheckBox.IsChecked ?? true;
        _settings.StopOtherServerOnStart = stopOtherServer;
        _localModelCoordinator.StopOtherServerOnStart = stopOtherServer;
        StatusText.Text = stopOtherServer
            ? "Запуск одного сервера останавливает другой."
            : "Серверы могут работать одновременно.";
        await SaveSettingsAsync(showWarning: true);
    }

    private async void RestoreLocalEngineButton_Click(object sender, RoutedEventArgs e)
    {
        if (IsCloudMode)
        {
            StatusText.Text = "В режиме Cloud локальный движок не запускается.";
            return;
        }

        if (_localModelCoordinator.LastLaunchSnapshot is null)
        {
            StatusText.Text = "Нет сохранённого снимка успешного запуска текстовой модели.";
            MessageBox.Show(
                "Нет сохранённого снимка успешного запуска текстовой модели. Сначала запусти текстовую модель.",
                "Восстановление текстовой модели",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        RestoreLocalEngineButton.IsEnabled = false;
        try
        {
            StatusText.Text = "Восстановление текстовой модели...";
            AppendLog("[LAP] Ручное восстановление последней текстовой модели...");
            App.Logger?.Information("Ручное восстановление последней текстовой модели.");

            LocalModelOperationResult result = await _localModelCoordinator.RestoreLocalEngineAsync(
                _windowClosingCancellation.Token);

            if (_isClosing || _windowClosingCancellation.IsCancellationRequested)
                return;

            if (result.Outcome == LocalModelOperationOutcome.Succeeded)
            {
                StatusText.Text = "Текстовая модель восстановлена.";
                AppendLog("[LAP] Текстовая модель восстановлена.");
                App.Logger?.Information("Текстовая модель восстановлена.");
                return;
            }

            if (result.Outcome == LocalModelOperationOutcome.AlreadyRunning)
            {
                StatusText.Text = "Текстовая модель уже запущена.";
                return;
            }

            if (result.Outcome == LocalModelOperationOutcome.CloudMode)
            {
                StatusText.Text = "В режиме Cloud локальный движок не запускается.";
                return;
            }

            string error = result.ErrorMessage ?? "Не удалось восстановить текстовую модель.";
            App.Logger?.Error($"Ошибка восстановления текстовой модели: {error}");
            AppendLog($"[LAP] Ошибка восстановления текстовой модели: {error}");
            StatusText.Text = "Ошибка восстановления текстовой модели.";
            MessageBox.Show(
                error,
                "Восстановление текстовой модели",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
        catch (OperationCanceledException) when (_windowClosingCancellation.IsCancellationRequested)
        {
            // Закрытие LAP.
        }
        catch (Exception ex)
        {
            App.Logger?.Error("Ошибка восстановления текстовой модели.", ex);
            AppendLog($"[LAP] Ошибка восстановления текстовой модели: {ex.Message}");
            StatusText.Text = "Ошибка восстановления текстовой модели.";
            MessageBox.Show(
                "Ошибка восстановления текстовой модели:\n\n" + ex.Message,
                "Восстановление текстовой модели",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
        finally
        {
            UpdateEngineControls(_engine.State);
        }
    }

    private async void StartEngineButton_Click(
        object sender,
        RoutedEventArgs e)
    {
        await StartLocalEngineFromUiAsync();
    }

    private async void ChatStartEngineButton_Click(object sender, RoutedEventArgs e)
    {
        await StartLocalEngineFromUiAsync();
    }

    private void ChatModelSettingsButton_Click(object sender, RoutedEventArgs e)
    {
        OpenSettingsSection(SettingsModelIndex);
    }

    private async Task StartLocalEngineFromUiAsync()
    {
        string? modelPath = ModelsList.SelectedItem is ModelDescriptor model
            ? model.FilePath
            : null;

        var request = new LocalEngineLaunchRequest(
            ExecutablePathTextBox.Text,
            modelPath,
            HostTextBox.Text,
            PortTextBox.Text,
            AdditionalArgumentsTextBox.Text);

        LocalModelOperationResult result = await _localModelCoordinator.StartLocalEngineAsync(request);

        if (result.Outcome != LocalModelOperationOutcome.Failed)
            return;

        if (result.EngineResult?.Outcome == LocalEngineStartOutcome.NotReady)
            return;

        if (result.EngineResult is { ErrorMessage: { } errorMessage } engineResult)
        {
            if (engineResult.ErrorTitle is null)
            {
                MessageBox.Show(errorMessage);
            }
            else
            {
                MessageBox.Show(
                    errorMessage,
                    engineResult.ErrorTitle,
                    MessageBoxButton.OK,
                    engineResult.IsError ? MessageBoxImage.Error : MessageBoxImage.Warning);
            }

            return;
        }

        MessageBox.Show(
            result.ErrorMessage ?? "Не удалось запустить llama-server.",
            "Ошибка запуска",
            MessageBoxButton.OK,
            MessageBoxImage.Error);
    }

    /// <summary>
    /// Освобождает память перед загрузкой llama-server: LAP-овский ace-server (музыка)
    /// не участвует в LocalModelCoordinator и раньше оставался в VRAM/RAM, пока
    /// llama-server пытался загрузить большую модель. Сервер запустится снова при
    /// следующей генерации музыки.
    /// </summary>
    private async Task ReleaseMusicServerMemoryBeforeLocalEngineStartAsync()
    {
        if (!_settings.StopOtherServerOnStart)
            return;

        if (_musicGenerationService.ServerState is
            not AceStepServerState.Running and
            not AceStepServerState.Starting)
            return;

        if (_musicGenerationService.UsesExternalServer)
        {
            AppendLog("[LAP] ace-server запущен не LAP; остаётся работать.");
            return;
        }

        AppendLog("[LAP] Останавливаю ace-server, чтобы освободить память перед загрузкой llama-server...");

        try
        {
            await _musicGenerationService.StopServerAsync();
            AppendLog("[LAP] ace-server остановлен; память освобождена.");
            App.Logger?.Information("ace-server остановлен перед запуском llama-server для освобождения памяти.");
        }
        catch (Exception ex)
        {
            AppendLog($"[LAP] Не удалось остановить ace-server: {ex.Message}");
            App.Logger?.Warning($"Не удалось остановить ace-server перед запуском llama-server: {ex.Message}");
        }
    }

    private Task<LocalEngineStartResult> StartLocalEngineCoreAsync(
        LocalEngineLaunchRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return RunOnUiThreadAsync(() => StartLocalEngineCoreOnUiThreadAsync(request));
    }

    private async Task<LocalEngineStartResult> StartLocalEngineCoreOnUiThreadAsync(
        LocalEngineLaunchRequest request)
    {
        if (IsCloudMode)
        {
            StatusText.Text = "В режиме Cloud локальный движок не запускается.";
            return new(LocalEngineStartOutcome.CloudMode);
        }

        if (_engine.State is EngineState.Starting or EngineState.Running or EngineState.Stopping)
        {
            StatusText.Text = "llama-server уже запущен или запускается. Повторный запуск заблокирован.";
            return new(LocalEngineStartOutcome.AlreadyRunning);
        }

        if (string.IsNullOrWhiteSpace(request.ModelPath))
        {
            return new(
                LocalEngineStartOutcome.InvalidRequest,
                "Сначала выбери модель из библиотеки.",
                "Модель не выбрана");
        }

        string modelPath = request.ModelPath;

        if (!System.IO.File.Exists(modelPath))
        {
            StatusText.Text = "Файл модели не найден.";

            return new(
                LocalEngineStartOutcome.InvalidRequest,
                $"Файл модели не существует или недоступен:\n{modelPath}\n\n" +
                "Повторно просканируй каталог моделей.",
                "Файл модели недоступен");
        }

        if (!int.TryParse(
                request.PortText,
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out int port) ||
            port is < 1 or > 65535)
        {
            return new(
                LocalEngineStartOutcome.InvalidRequest,
                "Некорректный Port.");
        }

        string executablePath = request.ExecutablePath?.Trim() ?? string.Empty;
        if (executablePath.Length == 0)
        {
            return new(
                LocalEngineStartOutcome.InvalidRequest,
                "Укажи путь к llama-server.exe.");
        }

        string host = request.Host?.Trim() ?? string.Empty;
        if (host.Length == 0)
        {
            return new(
                LocalEngineStartOutcome.InvalidRequest,
                "Укажи Host.");
        }

        if (!LlamaLaunchArguments.TryParse(
                request.AdditionalArgumentsText ?? string.Empty,
                out IReadOnlyList<string> additionalArguments,
                out string? additionalArgumentsError))
        {
            string errorMessage = additionalArgumentsError ?? "Некорректные дополнительные аргументы запуска.";
            AppendLog($"[LAP] Ошибка дополнительных аргументов запуска: {errorMessage}");
            App.Logger?.Error($"Ошибка дополнительных аргументов запуска: {errorMessage}");
            StatusText.Text = "Ошибка в дополнительных аргументах запуска.";
            return new(
                LocalEngineStartOutcome.InvalidRequest,
                errorMessage,
                "Дополнительные аргументы запуска");
        }

        IReadOnlyList<string> conflictingArguments = LlamaLaunchArguments.FindConflicts(additionalArguments);
        if (conflictingArguments.Count > 0)
        {
            string conflictMessage =
                "Дополнительные аргументы содержат параметры, которыми управляет LAP: " +
                string.Join(", ", conflictingArguments) +
                ".\n\nЭти параметры нельзя переопределять вручную:\n" +
                "-m / --model — модель задаётся в библиотеке моделей;\n" +
                "-c / --ctx-size — размер контекста задаётся в настройках LAP;\n" +
                "-ngl / --gpu-layers / --n-gpu-layers — GPU Layers задаются в настройках LAP;\n" +
                "--host и --port — задаются в настройках LAP.";
            AppendLog($"[LAP] Конфликт дополнительных аргументов запуска: {string.Join(", ", conflictingArguments)}");
            App.Logger?.Error(conflictMessage);
            StatusText.Text = "Конфликт дополнительных аргументов с параметрами LAP.";
            return new(
                LocalEngineStartOutcome.InvalidRequest,
                conflictMessage,
                "Конфликт аргументов запуска");
        }

        ResourcePlan plan;
        try
        {
            _settings.ResourceMode = GetSelectedResourceMode().ToString();
            CaptureSettingsFromControls();
            ModelResourceInfo modelInfo = _ggufMetadataReader.Read(modelPath);
            _currentModelResourceInfo = modelInfo;
            plan = CreateResourcePlan(_resourceProbe.Capture(), modelInfo);
            _currentResourcePlan = plan;
            ShowResourcePlan(plan);
        }
        catch (Exception ex)
        {
            return new(
                LocalEngineStartOutcome.PlanFailed,
                $"Не удалось сформировать план запуска: {ex.Message}",
                "План ресурсов");
        }

        if (!plan.CanStart)
        {
            string reason = string.Join(Environment.NewLine, plan.Warnings);
            return new(
                LocalEngineStartOutcome.InvalidRequest,
                $"Запуск не разрешён: резерв ответа и страховочный запас не помещаются в контекст.\n\n{reason}",
                "Невозможно запустить модель");
        }

        var options = new EngineLaunchOptions
        {
            ExecutablePath = executablePath,
            ModelPath = modelPath,
            Host = host,
            Port = port,
            ContextSize = plan.ContextSize,
            GpuLayers = plan.GpuLayers,
            AdditionalArguments = additionalArguments
        };

        _resourceConfigurationLocked = true;
        UpdateEngineControls(_engine.State);
        try
        {
            await SaveSettingsAsync(showWarning: true);

            string formattedArguments = additionalArguments.Count == 0
                ? "(не заданы)"
                : LlamaLaunchArguments.FormatForLog(additionalArguments);
            AppendLog($"[LAP] Дополнительные аргументы запуска llama-server ({additionalArguments.Count}): {formattedArguments}");
            App.Logger?.Information(
                $"Дополнительные аргументы запуска llama-server ({additionalArguments.Count}): {formattedArguments}");

            await ReleaseMusicServerMemoryBeforeLocalEngineStartAsync();

            StartEngineButton.IsEnabled = false;
            StatusText.Text = "Запуск llama-server...";

            _serverAddress = null;
            _apiModelId = null;
            _contextManager = null;
            _contextBudget = null;
            _contextWindowTokens = null;

            ConnectApiButton.IsEnabled = false;
            SendMessageButton.IsEnabled = false;

            _activeResourcePlan = plan;
            ShowResourcePlan(plan);
            await _engine.StartAsync(options);

            AppendLog("[LAP] Процесс llama-server создан; ожидание подтверждения готовности API...");
            App.Logger?.Information("Процесс llama-server создан; ожидание подтверждения готовности API.");

            _contextWindowTokens = plan.ContextSize;

            if (_engine.State == EngineState.Running)
            {
                await ConnectApiAsync(waitUntilReady: true);
            }

            if (_engine.State == EngineState.Running &&
                _apiModelId is not null &&
                _contextBudget is not null)
            {
                AppendLog($"[LAP] llama-server готов к запросам. Модель: {_apiModelId}");
                App.Logger?.Information($"llama-server готов к запросам. Модель: {_apiModelId}");
                return new(LocalEngineStartOutcome.Started);
            }

            const string notReadyMessage =
                "Процесс llama-server создан, но готовность API не подтверждена; запуск модели не считается завершённым.";
            AppendLog($"[LAP] {notReadyMessage}");
            App.Logger?.Warning(notReadyMessage);
            return new(LocalEngineStartOutcome.NotReady);
        }
        catch (Exception ex)
        {
            ResetActivePlanAfterConnectionFailure();
            _contextWindowTokens = null;

            StatusText.Text = "Ошибка запуска движка.";
            AppendLog($"[LAP] Ошибка запуска llama-server: {ex.Message}");
            App.Logger?.Error("Ошибка запуска llama-server.", ex);

            return new(
                LocalEngineStartOutcome.Failed,
                ex.Message,
                "Ошибка запуска",
                IsError: true);
        }
        finally
        {
            if (_engine.State is EngineState.Stopped or EngineState.Faulted)
            {
                ClearEngineSession();
            }
            UpdateEngineControls(_engine.State);
        }
    }

    private async void StopEngineButton_Click(
        object sender,
        RoutedEventArgs e)
    {
        await StopLocalEngineFromUiAsync();
    }

    private async void ChatStopEngineButton_Click(object sender, RoutedEventArgs e)
    {
        await StopLocalEngineFromUiAsync();
    }

    private async Task StopLocalEngineFromUiAsync()
    {
        LocalModelOperationResult result = await _localModelCoordinator.StopLocalEngineAsync();

        if (result.Outcome == LocalModelOperationOutcome.Failed)
        {
            StatusText.Text = "Ошибка остановки.";
            MessageBox.Show(
                result.ErrorMessage ?? "Не удалось остановить llama-server.",
                "Ошибка остановки",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
    }

    private Task<LocalEngineStopResult> StopLocalEngineCoreAsync()
    {
        return RunOnUiThreadAsync(
            () => StopLocalEngineCoreOnUiThreadAsync(preserveActiveGeneration: false));
    }

    private Task<LocalEngineStopResult> StopLocalEngineForImageOperationAsync()
    {
        return RunOnUiThreadAsync(
            () => StopLocalEngineCoreOnUiThreadAsync(preserveActiveGeneration: true));
    }

    private async Task<LocalEngineStopResult> StopLocalEngineCoreOnUiThreadAsync(
        bool preserveActiveGeneration)
    {
        if (IsCloudMode)
            return new(LocalEngineStopOutcome.CloudMode);

        StopEngineButton.IsEnabled = false;
        if (!preserveActiveGeneration)
            _apiConnectionCancellation?.Cancel();
        StatusText.Text = "Остановка llama-server...";

        try
        {
            bool previousPreserve = Volatile.Read(ref _preserveSessionOnEngineStop);
            Volatile.Write(ref _preserveSessionOnEngineStop, preserveActiveGeneration);
            try
            {
                await _engine.StopAsync();
            }
            finally
            {
                Volatile.Write(ref _preserveSessionOnEngineStop, previousPreserve);
            }

            // При остановке ради запуска sd-server не сбрасываем сессию и не
            // отменяем текущую генерацию: после операции llama-server будет восстановлен.
            if (!preserveActiveGeneration)
                ClearEngineSession();

            StatusText.Text = "Движок остановлен.";
            return new(LocalEngineStopOutcome.Stopped);
        }
        catch (Exception ex)
        {
            StatusText.Text = "Ошибка остановки.";

            return new(LocalEngineStopOutcome.Failed, ex.Message);
        }
        finally
        {
            UpdateEngineControls(_engine.State);
        }
    }

    private async Task<T> RunOnUiThreadAsync<T>(Func<Task<T>> operation)
    {
        if (Dispatcher.CheckAccess())
            return await operation();

        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
            throw new OperationCanceledException("Окно приложения закрывается.");

        return await await Dispatcher.InvokeAsync(operation);
    }

    private async void ConnectApiButton_Click(
        object sender,
        RoutedEventArgs e)
    {
        await ConnectApiAsync(waitUntilReady: false);
    }

    private async Task ConnectApiAsync(bool waitUntilReady)
    {
        if (_apiConnectionTask is { IsCompleted: false } ||
            _apiConnectionCancellation is not null)
        {
            return;
        }

        Task connectionTask = ConnectApiCoreAsync(waitUntilReady);
        _apiConnectionTask = connectionTask;

        try
        {
            await connectionTask;
        }
        finally
        {
            if (ReferenceEquals(_apiConnectionTask, connectionTask))
                _apiConnectionTask = null;
        }
    }

    private async Task ConnectApiCoreAsync(bool waitUntilReady)
    {
        if (_apiConnectionCancellation is not null)
            return;

        _agentModelClient = null;
        _agentOrchestrators.Clear();

        if (IsCloudMode)
        {
            await ConnectCloudApiAsync();
            return;
        }

        if (_engine.State != EngineState.Running)
        {
            StatusText.Text = "Сначала запусти движок.";
            return;
        }

        if (_contextWindowTokens is null)
        {
            StatusText.Text = "Не удалось определить размер контекста.";
            return;
        }

        if (!int.TryParse(
                PortTextBox.Text,
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out int port) ||
            port is < 1 or > 65535)
        {
            StatusText.Text = "Некорректный Port.";
            return;
        }

        string host = HostTextBox.Text.Trim();

        if (string.IsNullOrWhiteSpace(host))
        {
            StatusText.Text = "Некорректный Host.";
            return;
        }

        Uri serverAddress = new UriBuilder(
            Uri.UriSchemeHttp,
            host,
            port).Uri;

        var connectionCancellation =
            CancellationTokenSource.CreateLinkedTokenSource(
                _windowClosingCancellation.Token);
        _apiConnectionCancellation = connectionCancellation;

        using var timeoutCancellation = waitUntilReady
            ? new CancellationTokenSource(ApiConnectionTimeout)
            : null;
        using var requestCancellation = timeoutCancellation is null
            ? CancellationTokenSource.CreateLinkedTokenSource(
                connectionCancellation.Token)
            : CancellationTokenSource.CreateLinkedTokenSource(
                connectionCancellation.Token,
                timeoutCancellation.Token);

        ConnectApiButton.IsEnabled = false;
        SendMessageButton.IsEnabled = false;
        StatusText.Text = waitUntilReady
            ? "Ожидание загрузки модели и готовности API..."
            : "Подключение к API...";

        Exception? lastError = null;
        try
        {
            while (true)
            {
                requestCancellation.Token.ThrowIfCancellationRequested();

                if (_engine.State != EngineState.Running)
                {
                    StatusText.Text = "Ожидание подключения отменено: движок остановлен.";
                    return;
                }

                IReadOnlyList<string>? models = null;
                try
                {
                    models = await _localApiClient.GetModelsAsync(
                        serverAddress,
                        requestCancellation.Token);
                }
                catch (OperationCanceledException)
                    when (requestCancellation.IsCancellationRequested)
                {
                    throw;
                }
                catch (HttpRequestException ex)
                    when (IsTransientApiFailure(ex))
                {
                    lastError = ex;
                }
                catch (IOException ex)
                {
                    lastError = ex;
                }

                if (models is { Count: > 0 })
                {
                    if (_engine.State != EngineState.Running ||
                        requestCancellation.IsCancellationRequested)
                    {
                        return;
                    }

                    InitializeApiConnection(serverAddress, models[0], _localApiClient, cloud: false);
                    if (_activeResourcePlan is not { CanStart: true })
                    {
                        ClearApiConnection();
                        ResetActivePlanAfterConnectionFailure();
                        StatusText.Text = "Подключение отключено: план ресурсов не допускает запуск.";
                    }
                    else
                    {
                        ConfigureAgentModelClient(
                            new LlamaCppAgentModelClient(
                                _httpClient,
                                serverAddress,
                                models[0],
                                _activeResourcePlan.MaxOutputTokens));
                    }
                    return;
                }

                if (models is not null)
                {
                    lastError = new InvalidOperationException(
                        "API доступен, но не вернул ни одной модели.");
                }

                if (!waitUntilReady)
                {
            ResetActivePlanAfterConnectionFailure();
                    StatusText.Text = "Не удалось подключиться к API.";
                    MessageBox.Show(
                        lastError?.Message ?? "API не вернул список моделей.",
                        "Ошибка подключения",
                        MessageBoxButton.OK,
                        MessageBoxImage.Error);
                    return;
                }

                await Task.Delay(
                    ApiConnectionRetryDelay,
                    requestCancellation.Token);
            }
        }

        catch (OperationCanceledException)
        {
            bool timedOut = timeoutCancellation?.IsCancellationRequested == true;
            if (timeoutCancellation?.IsCancellationRequested == true &&
                !_windowClosingCancellation.IsCancellationRequested &&
                _engine.State == EngineState.Running)
            {
                StatusText.Text =
                    "Время ожидания API истекло. Можно повторить подключение вручную.";
                AppendLog("[LAP] Тайм-аут ожидания готовности API llama-server.");
                App.Logger?.Warning("Тайм-аут ожидания готовности API llama-server.");

                MessageBox.Show(
                    "Не удалось дождаться готовности API за 5 минут. " +
                    "Проверь вывод llama-server и повтори подключение кнопкой «Подключить API».",
                    "Тайм-аут подключения",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }

            if (timedOut || _engine.State is EngineState.Stopping or EngineState.Stopped or EngineState.Faulted)
            {
                ResetActivePlanAfterConnectionFailure();
            }
            else if (!_windowClosingCancellation.IsCancellationRequested)
            {
                StatusText.Text = _engine.State == EngineState.Running
                    ? "Подключение к API отменено."
                    : "Ожидание подключения прекращено: движок остановлен.";

                if (_engine.State == EngineState.Running)
                {
                    ResetActivePlanAfterConnectionFailure();
                }
            }
        }
        catch (Exception ex)
        {
            ClearApiConnection();
            ResetActivePlanAfterConnectionFailure();
            StatusText.Text = "Не удалось подключиться к API.";
            AppendLog($"[LAP] Ошибка подключения к API llama-server: {ex.Message}");
            App.Logger?.Error("Ошибка подключения к API llama-server.", ex);

            MessageBox.Show(
                ex.Message,
                "Ошибка подключения",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        finally
        {
            if (ReferenceEquals(
                    _apiConnectionCancellation,
                    connectionCancellation))
            {
                _apiConnectionCancellation = null;
            }

            connectionCancellation.Dispose();
            UpdateEngineControls(_engine.State);
        }
    }

    private static bool IsTransientApiFailure(HttpRequestException exception)
    {
        if (exception.StatusCode is not { } statusCode)
            return true;

        int status = (int)statusCode;
        return status is 408 or 429 || status >= 500;
    }

    private async Task ConnectCloudApiAsync()
    {
        _agentModelClient = null;
        _agentOrchestrators.Clear();
        _apiClient = _localApiClient;
        _serverAddress = null;
        _apiModelId = null;
        _contextManager = null;
        _contextBudget = null;
        _contextWindowTokens = null;

        if (string.IsNullOrWhiteSpace(_settings.CloudBaseUrl) ||
            string.IsNullOrWhiteSpace(_settings.CloudModelId))
        {
            CloudStatusText.Text = "Ошибка конфигурации: задайте Base URL и Model ID.";
            StatusText.Text = CloudStatusText.Text;
            UpdateEngineControls(_engine.State);
            return;
        }

        string apiKey;
        try
        {
            apiKey = await _apiKeyStore.LoadAsync(_windowClosingCancellation.Token)
                ?? throw new InvalidOperationException("API Key не сохранён. Сначала сохрани ключ через DPAPI.");
        }
        catch (OperationCanceledException) when (_windowClosingCancellation.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            CloudStatusText.Text = "Ошибка конфигурации: сохранённый API Key недоступен.";
            StatusText.Text = CloudStatusText.Text;
            UpdateEngineControls(_engine.State);
            return;
        }

        try
        {
            Uri apiRoot = OpenAiCompatibleCloudApiClient.NormalizeApiRoot(_settings.CloudBaseUrl);
            var cloudClient = new OpenAiCompatibleCloudApiClient(
                _httpClient,
                _settings.CloudBaseUrl,
                _settings.CloudModelId,
                apiKey);

            // The cloud client returns its manually configured model ID without requiring /v1/models.
            InitializeApiConnection(
                apiRoot,
                _settings.CloudModelId.Trim(),
                cloudClient,
                cloud: true);
            ConfigureAgentModelClient(
                new OpenAiCompatibleCloudAgentModelClient(
                    _httpClient,
                    _settings.CloudBaseUrl,
                    _settings.CloudModelId,
                    apiKey,
                    _settings.CloudMaxOutputTokens));
            CloudStatusText.Text = "Облачный клиент готов к запросам. Доступность API ещё не проверялась.";
            StatusText.Text = _selectedConversationId is null
                ? "Облачный клиент готов к запросам. Создайте или выберите разговор."
                : $"Облачный клиент готов к запросам. Бюджет истории: {_contextBudget!.AvailablePromptTokens} токенов.";
        }
        catch (Exception ex)
        {
            ClearApiConnection();
            CloudStatusText.Text = "Ошибка конфигурации: не удалось подготовить Cloud API.";
            StatusText.Text = CloudStatusText.Text;
        }
        finally
        {
            UpdateEngineControls(_engine.State);
        }
    }

    private void InitializeApiConnection(
        Uri serverAddress,
        string modelId,
        IInferenceApiClient apiClient,
        bool cloud)
    {
        if (cloud)
        {
            if (_settings.CloudContextWindowTokens <= 0 ||
                _settings.CloudMaxOutputTokens <= 0 ||
                _settings.CloudSafetyMarginTokens < 0 ||
                (long)_settings.CloudMaxOutputTokens + _settings.CloudSafetyMarginTokens >= _settings.CloudContextWindowTokens)
            {
                ClearApiConnection();
                throw new InvalidOperationException("Cloud context window, output reserve или safety margin настроены некорректно.");
            }

            _apiClient = apiClient;
            _serverAddress = serverAddress;
            _apiModelId = modelId;
            _contextWindowTokens = _settings.CloudContextWindowTokens;
            _contextManager = new ContextManager(new ApproximateTokenCounter());
            _contextBudget = new ContextBudget(
                _settings.CloudContextWindowTokens,
                _settings.CloudMaxOutputTokens,
                _settings.CloudSafetyMarginTokens);
            UpdateConversationActionAvailability();
            return;
        }

        if (_activeResourcePlan is not { CanStart: true } plan)
        {
            ClearApiConnection();
            StatusText.Text = "Нет допустимого активного плана ресурсов; подключение чата отключено.";
            return;
        }

        _serverAddress = serverAddress;
        _apiModelId = modelId;
        _apiClient = _localApiClient;
        _contextWindowTokens = plan.ContextSize;

        var tokenCounter = new LlamaCppTokenCounter(
            _httpClient,
            _serverAddress);

        _contextManager = new ContextManager(tokenCounter);
        _contextBudget = new ContextBudget(
            contextWindowTokens: plan.ContextSize,
            reservedOutputTokens: plan.MaxOutputTokens,
            safetyMarginTokens: plan.SafetyMarginTokens);

        StatusText.Text = _selectedConversationId is null
            ? "API подключён. Создайте или выберите разговор."
            : $"API подключён. История текущего разговора сохранена в памяти. " +
              $"Бюджет истории: {_contextBudget.AvailablePromptTokens} токенов.";
        UpdateConversationActionAvailability();
        UpdateAgentContextUsage();
    }

    private void ConfigureAgentModelClient(IAgentModelClient client)
    {
        _agentModelClient = client ?? throw new ArgumentNullException(nameof(client));
        _agentOrchestrators.Clear();
    }

    private List<string> GetAgentAllowedRoots()
    {
        var allowedRoots = new List<string>(_agentAllowedDirectories);
        if (allowedRoots.Count == 0)
            allowedRoots.Add(_agentWorkspacePath);
        return allowedRoots;
    }

    private PowerShellSession GetOrCreatePowerShellSession(
        Guid conversationId,
        IReadOnlyList<string> allowedRoots)
    {
        if (_powerShellSessions.TryGetValue(conversationId, out PowerShellSession? existing))
            return existing;

        var session = new PowerShellSession(
            new PowerShellToolOptions(allowedRoots, extraAutoApprovedCommands: GetExtraPowerShellCommands()),
            conversationId);
        _powerShellSessions[conversationId] = session;
        return session;
    }

    private void ReleaseAgentConversationState(Guid conversationId)
    {
        _agentHistories.Remove(conversationId);
        if (_liveToolConversationId == conversationId)
            ResetLiveToolSteps();
        _agentOrchestrators.Remove(conversationId);
        _powerShellSessions.Remove(conversationId);
    }

    private AgentToolExecutor CreateAgentToolExecutor(
        IReadOnlyList<string> allowedRoots,
        PowerShellSession powerShellSession,
        bool withApprovalService)
    {
        var fileSystemOptions = new FileSystemToolOptions(allowedRoots);
        AgentToolRegistry fileSystemRegistry = FileSystemTools.CreateRegistry(fileSystemOptions);

        IReadOnlyList<IAgentTool> powerShellTools = PowerShellTools.CreateTools(powerShellSession);

        // Инструменты изображений переиспользуются: перед запуском Agent им
        // передаются размеры, рассчитанные из явного запроса пользователя.
        _imageGenerationTool ??= new ImageGenerationTool(_imageGenerationService);
        _upscaleImageTool ??= new UpscaleImageTool(_imageUpscaleService);
        ImageGenerationTool imageGenerationTool = _imageGenerationTool;
        UpscaleImageTool upscaleImageTool = _upscaleImageTool;
        imageGenerationTool.SizePlan = _agentImageSizePlan;
        upscaleImageTool.SizePlan = _agentImageSizePlan;
        _musicGenerationTool ??= new MusicGenerationTool(_musicGenerationService);
        MusicGenerationTool musicGenerationTool = _musicGenerationTool;

        var tools = new List<IAgentTool>(fileSystemRegistry.Tools);
        tools.AddRange(powerShellTools);
        tools.Add(imageGenerationTool);
        tools.Add(upscaleImageTool);
        tools.Add(musicGenerationTool);
        if (_settings.AgentInternetAccessEnabled || _settings.AgentExtendedToolsEnabled)
        {
            tools.AddRange(ExtendedTools.CreateTools(
                fileSystemOptions,
                internetEnabled: _settings.AgentInternetAccessEnabled,
                extendedEnabled: _settings.AgentExtendedToolsEnabled,
                questionService: new WpfAgentQuestionService(this),
                todoStore: _agentTodoStore));
        }

        if (_settings.AgentComputerControlEnabled)
            tools.AddRange(ComputerTools.CreateTools(_agentWorkspacePath));

        var registry = new AgentToolRegistry(tools);

        IAgentPermissionPolicy basePermissionPolicy = new ComputerUseAgentPermissionPolicy(
            new ExtendedToolPermissionPolicy(
                new PowerShellAgentPermissionPolicy(
                    FileSystemTools.CreatePermissionPolicy(),
                    powerShellSession)));
        IAgentPermissionPolicy permissionPolicy = new AutoApproveAgentPermissionPolicy(
            new MediaGenerationAgentPermissionPolicy(basePermissionPolicy),
            () => _settings.AgentAutoApproveAll);
        IAgentApprovalService? approvalService = withApprovalService
            ? new WpfAgentApprovalService(
                this,
                allowedRoots,
                () => powerShellSession.GetWorkingDirectory())
            : null;

        return new AgentToolExecutor(registry, permissionPolicy, approvalService);
    }

    /// <summary>
    /// Передаёт инструментам изображений план размеров из явного запроса пользователя.
    /// null сбрасывает план, чтобы обычная генерация шла без ограничений.
    /// </summary>
    private void SetAgentImageSizePlan(ImageSizePlan? plan)
    {
        _agentImageSizePlan = plan;
        if (_imageGenerationTool is not null)
            _imageGenerationTool.SizePlan = plan;
        if (_upscaleImageTool is not null)
            _upscaleImageTool.SizePlan = plan;
    }

    private AgentOrchestrator GetAgentOrchestrator(Guid conversationId)
    {
        if (_agentModelClient is null)
            throw new InvalidOperationException("Агентская модель не подключена. Переподключите API.");

        if (_agentOrchestrators.TryGetValue(conversationId, out AgentOrchestrator? existing))
            return existing;

        Directory.CreateDirectory(_agentWorkspacePath);
        List<string> allowedRoots = GetAgentAllowedRoots();
        PowerShellSession powerShellSession = GetOrCreatePowerShellSession(conversationId, allowedRoots);
        AgentToolExecutor executor = CreateAgentToolExecutor(
            allowedRoots,
            powerShellSession,
            withApprovalService: true);
        _agentToolDefinitions = executor.GetAvailableTools();
        AgentContextLimiter? contextLimiter = GetAgentContextBudget() is { } agentBudget
            ? new AgentContextLimiter(agentBudget)
            : null;
        var orchestrator = new AgentOrchestrator(
            _agentModelClient,
            executor,
            contextLimiter: contextLimiter);
        _agentOrchestrators[conversationId] = orchestrator;
        return orchestrator;
    }

    private AgentContextBudget? GetAgentContextBudget()
    {
        if (_contextBudget is not { } contextBudget)
            return null;

        try
        {
            return new AgentContextBudget(
                contextBudget.ContextWindowTokens,
                contextBudget.ReservedOutputTokens,
                contextBudget.SafetyMarginTokens);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private IReadOnlyList<AgentToolDefinition> GetAgentToolDefinitions()
    {
        if (_agentToolDefinitions is not null)
            return _agentToolDefinitions;

        try
        {
            Directory.CreateDirectory(_agentWorkspacePath);
            List<string> allowedRoots = GetAgentAllowedRoots();
            var temporaryPowerShellSession = new PowerShellSession(
                new PowerShellToolOptions(allowedRoots, extraAutoApprovedCommands: GetExtraPowerShellCommands()));
            AgentToolExecutor executor = CreateAgentToolExecutor(
                allowedRoots,
                temporaryPowerShellSession,
                withApprovalService: false);
            _agentToolDefinitions = executor.GetAvailableTools();
            return _agentToolDefinitions;
        }
        catch (Exception ex) when (
            ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException or System.Security.SecurityException)
        {
            App.Logger?.Error("Не удалось получить описания инструментов Agent для расчёта контекста.", ex);
            return Array.Empty<AgentToolDefinition>();
        }
    }

    /// <summary>
    /// Показывает в Agent-режиме оценку токенов текущего промпта Agent и доступный бюджет промпта,
    /// рассчитанные тем же AgentContextLimiter, который применяется перед запросом модели.
    /// </summary>
    private void UpdateAgentContextUsage()
    {
        if (AgentContextUsageText is null)
            return;

        if (!IsAgentMode)
        {
            AgentContextUsageText.Visibility = Visibility.Collapsed;
            return;
        }

        AgentContextUsageText.Visibility = Visibility.Visible;

        AgentContextBudget? budget = GetAgentContextBudget();
        if (budget is null)
        {
            AgentContextUsageText.Text = "Контекст Agent: история ≈ — / — токенов";
            return;
        }

        var limiter = new AgentContextLimiter(budget);
        AgentMessage systemPrompt = CreateAgentSystemPrompt();
        var messages = new List<AgentMessage>
        {
            systemPrompt
        };

        if (_selectedConversationId is { } conversationId &&
            _agentHistories.TryGetValue(conversationId, out List<AgentMessage>? history))
        {
            messages.AddRange(history);
        }

        IReadOnlyList<AgentToolDefinition> tools = GetAgentToolDefinitions();
        // Показываем размер истории после того же сокращения, которое выполняется
        // перед запросом модели. Служебный промпт и описания инструментов — постоянная
        // часть промпта, поэтому в только что созданном чате история равна нулю.
        AgentContextLimitResult limit = limiter.Limit(messages, tools);
        int baseTokens =
            limiter.EstimatePromptTokens(new[] { systemPrompt }) +
            limiter.EstimatePromptTokens(Array.Empty<AgentMessage>(), tools);
        int historyTokens = Math.Max(0, limit.EstimatedPromptTokens - baseTokens);
        int historyBudget = Math.Max(0, budget.AvailablePromptTokens - baseTokens);
        string usageText =
            $"Контекст Agent: история ≈ {historyTokens:n0} / {historyBudget:n0} токенов";
        if (limit.DroppedMessages > 0)
            usageText += $" · сокращено сообщений: {limit.DroppedMessages}";
        AgentContextUsageText.Text = usageText;
        AgentContextUsageText.ToolTip =
            $"Оценка истории сообщений после сокращения старой истории. " +
            $"Служебный промпт и описания инструментов занимают ≈ {baseTokens:n0} токенов; " +
            $"полный бюджет промпта — {budget.AvailablePromptTokens:n0} токенов " +
            "(контекст модели минус резерв ответа и запас).";
    }

    private AgentMessage CreateAgentSystemPrompt()
    {
        string additionalDirectories = _agentAllowedDirectories.Count > 1
            ? $" Доп. разрешённые каталоги: {string.Join("; ", _agentAllowedDirectories.Skip(1))}."
            : string.Empty;
        string computerTools = _settings.AgentComputerControlEnabled
            ? " Управление ПК (тест, с подтверждением): DesktopInput (мышь/клавиатура), OpenApplication (запуск программ), TakeScreenshot (снимок экрана в чат)."
            : string.Empty;

        return new AgentMessage(
            AgentMessageRole.System,
            $"Ты — Agent в LAP. Рабочая папка: {_agentWorkspacePath}; относительные пути — от неё, другие каталоги запрещены.{additionalDirectories} " +
            "Файлы меняй файловыми инструментами, команды — через RunPowerShell (разрешённые сразу, остальные с подтверждением, запрещённые не выполняются). " +
            "Инструменты по названиям: WebFetch/WebSearch — интернет; Grep/Glob — поиск; ApplyPatch/MultiEdit — правки; TodoWrite/TodoRead — задачи; AskUser — вопрос пользователю; generate_image/upscale_image — изображения." +
            computerTools + " " +
            "Изображения в высоком разрешении (HD, Full HD, 2K, 4K): определи целевое разрешение и формат из запроса; размер генерации = целевое разрешение / 4 по каждой стороне " +
            "(16:9: HD 320x180, Full HD 480x270, 2K 640x360, 4K 960x540; для 9:16 поменяй стороны). Всегда передавай в generate_image width и height по формату; " +
            "без явного формата выбери его по содержанию (пейзаж 16:9, портрет 9:16 или 1:1) и не используй квадрат для не-квадратного формата. " +
            "После генерации вызови upscale_image с image_path и точными target_width/target_height (без repeats); при несовпадении размера повтори. " +
            "Верни итоговый файл upscale_image. Не вызывай upscale_image без запроса высокого разрешения или увеличения.");
    }

    private bool IsAgentDirectoryChangeBlocked()
    {
        return _generationCancellation is not null ||
               _isSavingUserMessage ||
               _isConversationMutationInProgress ||
               _isLoadingConversation ||
               _isScanning ||
               _isApplyingCloudSettings ||
               _apiConnectionCancellation is not null;
    }

    private void UpdateAgentDirectoryButtons()
    {
        if (AgentAllowedDirectoriesList is null || RemoveAgentDirectoryButton is null || AddAgentDirectoryButton is null)
            return;

        bool blocked = IsAgentDirectoryChangeBlocked();
        AddAgentDirectoryButton.IsEnabled = !blocked;
        RemoveAgentDirectoryButton.IsEnabled = !blocked &&
            AgentAllowedDirectoriesList.SelectedIndex > 0 &&
            _agentAllowedDirectories.Count > 1;
    }

    private void AgentAllowedDirectoriesList_SelectionChanged(
        object sender,
        System.Windows.Controls.SelectionChangedEventArgs e)
    {
        UpdateAgentDirectoryButtons();
    }

    private async void AddAgentDirectoryButton_Click(object sender, RoutedEventArgs e)
    {
        if (IsAgentDirectoryChangeBlocked())
        {
            StatusText.Text = "Нельзя менять разрешённые папки Agent во время активной операции. Дождитесь её завершения.";
            return;
        }

        var dialog = new OpenFolderDialog
        {
            Title = "Выберите папку, доступную Agent",
            Multiselect = false
        };

        if (dialog.ShowDialog(this) != true || string.IsNullOrWhiteSpace(dialog.FolderName))
            return;

        string candidate;
        try
        {
            candidate = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dialog.FolderName.Trim()));
        }
        catch (Exception ex) when (
            ex is ArgumentException or NotSupportedException or PathTooLongException or System.Security.SecurityException)
        {
            StatusText.Text = "Некорректный путь папки.";
            return;
        }

        if (_agentAllowedDirectories.Any(directory =>
                string.Equals(directory, candidate, StringComparison.OrdinalIgnoreCase)))
        {
            StatusText.Text = $"Папка уже разрешена для Agent: {candidate}";
            return;
        }

        try
        {
            Directory.CreateDirectory(_agentWorkspacePath);
            var validationRoots = new List<string>(_agentAllowedDirectories) { candidate };
            _ = new FileSystemToolOptions(validationRoots);
        }
        catch (Exception ex) when (
            ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException or System.Security.SecurityException)
        {
            StatusText.Text = "Папка не может быть разрешена для Agent.";
            MessageBox.Show(
                $"Не удалось добавить папку:\n{candidate}\n\n{ex.Message}",
                "Разрешённые папки Agent",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        _agentAllowedDirectories.Add(candidate);
        _settings.AgentAllowedDirectories = new List<string>(_agentAllowedDirectories);
        _agentOrchestrators.Clear();
        _powerShellSessions.Clear();
        _agentToolDefinitions = null;
        AgentAllowedDirectoriesList.Items.Refresh();
        UpdateAgentDirectoryButtons();
        UpdateAgentContextUsage();
        StatusText.Text = $"Папка добавлена в разрешённые для Agent: {candidate}";
        await SaveSettingsAsync(showWarning: true);
    }

    private async void RemoveAgentDirectoryButton_Click(object sender, RoutedEventArgs e)
    {
        if (IsAgentDirectoryChangeBlocked())
        {
            StatusText.Text = "Нельзя менять разрешённые папки Agent во время активной операции. Дождитесь её завершения.";
            return;
        }

        if (AgentAllowedDirectoriesList.SelectedItem is not string selected)
            return;

        int index = -1;
        for (int i = 0; i < _agentAllowedDirectories.Count; i++)
        {
            if (string.Equals(_agentAllowedDirectories[i], selected, StringComparison.OrdinalIgnoreCase))
            {
                index = i;
                break;
            }
        }

        if (index <= 0)
        {
            StatusText.Text = "Основную рабочую папку Agent нельзя удалить.";
            return;
        }

        _agentAllowedDirectories.RemoveAt(index);
        _settings.AgentAllowedDirectories = new List<string>(_agentAllowedDirectories);
        _agentOrchestrators.Clear();
        _powerShellSessions.Clear();
        _agentToolDefinitions = null;
        AgentAllowedDirectoriesList.SelectedIndex = -1;
        AgentAllowedDirectoriesList.Items.Refresh();
        UpdateAgentDirectoryButtons();
        UpdateAgentContextUsage();
        StatusText.Text = $"Папка удалена из разрешённых для Agent: {selected}";
        await SaveSettingsAsync(showWarning: true);
    }

    private List<AgentMessage> BuildAgentPriorMessages(Guid conversationId)
    {
        var priorMessages = new List<AgentMessage>
        {
            CreateAgentSystemPrompt()
        };

        if (_agentHistories.TryGetValue(conversationId, out List<AgentMessage>? history))
            priorMessages.AddRange(history);

        return priorMessages;
    }

    private async Task SaveAgentHistoryAsync(Guid conversationId, AgentRunResult agentResult)
    {
        ArgumentNullException.ThrowIfNull(agentResult);
        List<AgentMessage> history = SanitizeAgentHistory(agentResult.Messages);
        _agentHistories[conversationId] = history;
        // Живые шаги больше не нужны: история запуска уже сохранена.
        ResetLiveToolSteps();
        UpdateAgentContextUsage();
        await PersistAgentHistoryAsync(conversationId, history);
    }

    private async Task RestoreAgentHistoryAsync(
        Guid conversationId,
        IReadOnlyList<ChatMessage> chatMessages,
        CancellationToken cancellationToken)
    {
        if (_agentHistories.ContainsKey(conversationId))
            return;

        List<AgentMessage> history;
        try
        {
            string? json = await _conversationRepository.GetAgentHistoryJsonAsync(
                conversationId,
                cancellationToken);
            history = AgentHistoryDocument.Restore(chatMessages, json);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            App.Logger?.Error("Не удалось загрузить историю Agent.", ex);
            history = AgentHistoryDocument.Restore(chatMessages, null);
        }

        _agentHistories[conversationId] = SanitizeAgentHistory(history);
    }

    /// <summary>
    /// Дописывает шаг в память для промпта Agent. В SQLite ничего не пишет:
    /// тексты user/assistant уже сохранены как сообщения чата, а tool-элементов
    /// у такого шага нет.
    /// </summary>
    private void AppendAgentHistoryTurnAsync(Guid conversationId, string userContent, string assistantContent)
    {
        List<AgentMessage> history = _agentHistories.TryGetValue(conversationId, out List<AgentMessage>? existing)
            ? SanitizeAgentHistory(existing)
            : new List<AgentMessage>();
        history.Add(new AgentMessage(AgentMessageRole.User, userContent));
        history.Add(new AgentMessage(AgentMessageRole.Assistant, assistantContent));
        _agentHistories[conversationId] = history;
        UpdateAgentContextUsage();
    }

    private async Task PersistAgentHistoryAsync(Guid conversationId, List<AgentMessage> history)
    {
        try
        {
            // Храним только tool-шаги: обычные сообщения уже есть в StoredChatMessages.
            string json = AgentHistoryDocument.CreateJson(history, _chatHistory);
            await _conversationRepository.SaveAgentHistoryJsonAsync(
                conversationId,
                json,
                _windowClosingCancellation.Token);
        }
        catch (OperationCanceledException) when (_windowClosingCancellation.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            App.Logger?.Error("Не удалось сохранить историю Agent.", ex);
            StatusText.Text = "История Agent осталась в памяти, но не сохранена.";
        }
    }

    /// <summary>
    /// Убирает System-сообщения и неполные/некорректные группы tool-вызовов, чтобы в историю
    /// попадали только валидные последовательности User/Assistant/Tool.
    /// </summary>
    private static List<AgentMessage> SanitizeAgentHistory(IReadOnlyList<AgentMessage>? messages)
    {
        var sanitized = new List<AgentMessage>();
        if (messages is null)
            return sanitized;

        int index = 0;
        while (index < messages.Count)
        {
            AgentMessage? message = messages[index];
            if (message is null || message.Role == AgentMessageRole.System)
            {
                index++;
                continue;
            }

            if (message.Role == AgentMessageRole.Tool)
            {
                // Tool-результат без предшествующего Assistant(tool_calls) недопустим.
                index++;
                continue;
            }

            if (message.Role == AgentMessageRole.Assistant &&
                message.ToolCalls is { Count: > 0 } toolCalls)
            {
                int nextIndex = index + 1;
                var toolMessagesByCallId = new Dictionary<string, AgentMessage>(StringComparer.Ordinal);
                while (nextIndex < messages.Count && messages[nextIndex]?.Role == AgentMessageRole.Tool)
                {
                    AgentMessage? toolMessage = messages[nextIndex];
                    if (toolMessage is not null &&
                        !string.IsNullOrWhiteSpace(toolMessage.ToolCallId) &&
                        toolMessage.Content is not null &&
                        toolMessage.ToolCalls is not { Count: > 0 } &&
                        !toolMessagesByCallId.ContainsKey(toolMessage.ToolCallId))
                    {
                        toolMessagesByCallId[toolMessage.ToolCallId] = toolMessage;
                    }

                    nextIndex++;
                }

                var seenCallIds = new HashSet<string>(StringComparer.Ordinal);
                var matchedToolMessages = new List<AgentMessage>(toolCalls.Count);
                bool hasAllToolResults = message.ToolCallId is null;
                foreach (AgentToolCall? call in toolCalls)
                {
                    if (call is null ||
                        string.IsNullOrWhiteSpace(call.Id) ||
                        string.IsNullOrWhiteSpace(call.Name) ||
                        !seenCallIds.Add(call.Id) ||
                        !toolMessagesByCallId.TryGetValue(call.Id, out AgentMessage? toolMessage))
                    {
                        hasAllToolResults = false;
                        break;
                    }

                    matchedToolMessages.Add(toolMessage);
                }

                if (hasAllToolResults)
                {
                    sanitized.Add(message);
                    sanitized.AddRange(matchedToolMessages);
                }

                // Неполная группа tool_calls (и её tool-ответы) отбрасывается целиком.
                index = nextIndex;
                continue;
            }

            if (message.Role == AgentMessageRole.Assistant)
            {
                if (message.Content is not null && message.ToolCallId is null)
                    sanitized.Add(message);

                index++;
                continue;
            }

            if (message.Role == AgentMessageRole.User)
            {
                if (message.Content is not null &&
                    message.ToolCallId is null &&
                    message.ToolCalls is not { Count: > 0 })
                {
                    sanitized.Add(message);
                }

                index++;
                continue;
            }

            index++;
        }

        return sanitized;
    }

    private async void SendMessageButton_Click(
        object sender,
        RoutedEventArgs e)
    {
        if (_isSavingUserMessage)
            return;

        // Если генерация уже выполняется,
        // повторное нажатие отменяет её.
        if (_generationCancellation is not null)
        {
            _generationCancellation.Cancel();
            StatusText.Text = "Отправлена команда отмены генерации...";
            return;
        }

        await RunSendMessageAsync();
    }

    private async Task RunSendMessageAsync()
    {
        Task generationTask = SendMessageAsync();
        _generationTask = generationTask;

        try
        {
            await generationTask;
        }
        finally
        {
            if (ReferenceEquals(_generationTask, generationTask))
                _generationTask = null;
        }
    }

    /// <summary>Enter отправляет сообщение, Shift+Enter переносит строку (как в ChatGPT).</summary>
    private async void ChatInputTextBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || (Keyboard.Modifiers & ModifierKeys.Shift) != 0)
            return;

        e.Handled = true;
        if (_generationCancellation is not null || !SendMessageButton.IsEnabled)
            return;
        await RunSendMessageAsync();
    }

    private async Task SendMessageAsync()
    {
        bool useAgentMode = IsAgentMode;

        if (_editingUserMessageIndex is not null)
        {
            StatusText.Text = "Сначала сохраните или отмените редактирование сообщения.";
            return;
        }

        if (_isConversationMutationInProgress)
        {
            StatusText.Text = "Дождитесь завершения операции с историей разговора.";
            return;
        }

        if (_isLoadingConversation)
        {
            StatusText.Text = "Дождитесь загрузки истории разговора.";
            return;
        }

        if (_selectedConversationId is null)
        {
            StatusText.Text = "Сначала создайте или выберите разговор.";
            return;
        }

        string content = ChatInputTextBox.Text.Trim();

        if (string.IsNullOrWhiteSpace(content))
            return;

        if (_serverAddress is null ||
            _apiModelId is null ||
            _contextManager is null ||
            _contextBudget is null ||
            (!IsCloudMode && _activeResourcePlan is not { CanStart: true }))
        {
            StatusText.Text = "Сначала подключи API.";
            return;
        }

        if (_persistedMessageCount < _chatHistory.Count &&
            !await PersistPendingMessagesAsync())
        {
            StatusText.Text = "Не удалось сохранить предыдущий ответ. Новая генерация не запускалась.";
            return;
        }

        _isSavingUserMessage = true;
        UpdateConversationActionAvailability();
        StoredChatMessage savedUserMessage;
        try
        {
            savedUserMessage = await _conversationRepository.AddMessageAsync(
                _selectedConversationId.Value,
                ChatRole.User,
                content,
                cancellationToken: _windowClosingCancellation.Token);
        }
        catch (Exception ex)
        {
            if (!_windowClosingCancellation.IsCancellationRequested)
            {
                _isSavingUserMessage = false;
                UpdateConversationActionAvailability();
            }
            StatusText.Text = "Не удалось сохранить сообщение. Генерация не запускалась; повторите отправку.";
            ShowConversationStorageError("Не удалось сохранить сообщение пользователя", ex);
            return;
        }

        _isSavingUserMessage = false;
        _chatHistory.Add(new ChatMessage(
            ChatRole.User,
            content,
            Id: savedUserMessage.Id,
            ConversationId: _selectedConversationId,
            SequenceNumber: savedUserMessage.SequenceNumber,
            CreatedAt: savedUserMessage.CreatedAt));
        _persistedMessageCount = _chatHistory.Count;
        _hasUnsavedConversationChanges = false;

        await TryAutoTitleConversationAsync(_selectedConversationId.Value, content);
        ChatInputTextBox.Clear();
        await GenerateAssistantResponseAsync(_chatHistory.Count - 1, useAgentMode);
    }

    /// <summary>
    /// Запускает потоковую генерацию ответа для уже сохранённого сообщения
    /// пользователя. Используется отправкой, редактированием и повторной генерацией.
    /// </summary>
    private async Task GenerateAssistantResponseAsync(int userMessageIndex, bool useAgentMode)
    {
        if (_selectedConversationId is null)
            return;

        string content = _chatHistory[userMessageIndex].Content;

        var generationCancellation = new CancellationTokenSource();
        _generationCancellation = generationCancellation;
        var answerBuilder = new StringBuilder();
        ChatModeComboBox.IsEnabled = false;

        SendMessageButton.Content = "Отмена";
        ConnectApiButton.IsEnabled = false;
        UpdateConversationActionAvailability();

        // Ответ модели живёт в _chatHistory: его содержимое и статус обновляются здесь,
        // а область чата только показывает модель.
        int assistantMessageIndex = _chatHistory.Count;
        _chatHistory.Add(new ChatMessage(
            ChatRole.Assistant,
            string.Empty,
            ConversationId: _selectedConversationId,
            SequenceNumber: assistantMessageIndex,
            CreatedAt: DateTimeOffset.UtcNow,
            GenerationStatus: AssistantGenerationStatus.InProgress));
        _generationStats.Remove(assistantMessageIndex);
        RenderChatHistory();

        try
        {
            if (useAgentMode)
            {
                StatusText.Text = "Agent выполняет запрос...";

                Guid agentConversationId = _selectedConversationId.Value;
                List<AgentMessage> agentPriorMessages = BuildAgentPriorMessages(agentConversationId);

                // Явный формат и разрешение («2K 16:9») превращаются в точные числа:
                // инструменты не примут квадратную генерацию вместо запрошенного формата.
                SetAgentImageSizePlan(ImageSizePlanner.TryCreate(content));
                AgentRunResult agentResult;
                try
                {
                    ResetLiveToolSteps();
                    agentResult = await GetAgentOrchestrator(agentConversationId).RunAsync(
                        content,
                        priorMessages: agentPriorMessages,
                        cancellationToken: generationCancellation.Token,
                        onToolStarted: AgentToolStarted,
                        onToolFinished: AgentToolFinished);
                }
                finally
                {
                    SetAgentImageSizePlan(null);
                }

                // Сохраняем полный результат запуска (включая tool_calls и tool-результаты)
                // до проверки статуса: при достижении лимита итераций и при отмене
                // уже выполненные действия не теряются.
                await SaveAgentHistoryAsync(agentConversationId, agentResult);

                if (agentResult.Status == AgentRunStatus.Cancelled)
                {
                    RemoveAssistantMessage(assistantMessageIndex, "\n\n[ГЕНЕРАЦИЯ ОТМЕНЕНА]\n\n");
                    StatusText.Text = "Генерация ответа отменена.";
                    return;
                }

                IReadOnlyList<ChatMessageAttachmentDraft> agentAttachments =
                    ChatImageAttachmentExtractor.ExtractFromToolResults(agentResult.ToolResults);

                if (agentResult.Status != AgentRunStatus.Completed ||
                    string.IsNullOrWhiteSpace(agentResult.FinalAnswer))
                {
                    // Модель могла упасть уже после успешного инструмента: готовое
                    // изображение не теряется и сохраняется вместе с сообщением.
                    string agentError = DescribeAgentRunFailure(agentResult);
                    if (agentAttachments.Count > 0)
                        agentError += "\nИзображение, созданное до ошибки, сохранено ниже.";

                    _chatHistory[assistantMessageIndex] = _chatHistory[assistantMessageIndex] with
                    {
                        Content = agentError,
                        Attachments = agentAttachments.Count == 0 ? null : agentAttachments,
                        GenerationStatus = AssistantGenerationStatus.Failed
                    };
                    RenderChatHistory();
                    _hasUnsavedConversationChanges = true;
                    bool failedSaved = await PersistAssistantMessageAsync(assistantMessageIndex);
                    UpdateConversationActionAvailability();

                    StatusText.Text = failedSaved
                        ? (agentAttachments.Count > 0
                            ? "Agent: ошибка модели. Выполненные действия и изображения сохранены."
                            : "Agent: ошибка модели. Подробности в истории чата.")
                        : "Agent: ошибка модели; сообщение осталось в памяти, но не сохранено.";
                    return;
                }

                answerBuilder.Append(agentResult.FinalAnswer);
                string agentAnswer = agentResult.FinalAnswer;
                _chatHistory[assistantMessageIndex] = _chatHistory[assistantMessageIndex] with
                {
                    Content = agentAnswer,
                    Attachments = agentAttachments.Count == 0 ? null : agentAttachments,
                    GenerationStatus = AssistantGenerationStatus.Complete
                };
                // Скорость Agent-ответа: сумма токенов и времени всех запросов к модели за запуск.
                if (agentResult.Timings is { } agentTimings &&
                    (agentTimings.PredictedTokens > 0 || agentTimings.PredictedPerSecond > 0))
                {
                    _generationStats[assistantMessageIndex] = new ChatGenerationStats(
                        agentTimings.PredictedTokens > 0 ? agentTimings.PredictedTokens : null,
                        agentTimings.PredictedPerSecond > 0 ? agentTimings.PredictedPerSecond : null,
                        IsComplete: true);
                }
                RenderChatHistory();
                _hasUnsavedConversationChanges = true;
                bool agentAssistantSaved = await PersistAssistantMessageAsync(assistantMessageIndex);
                UpdateConversationActionAvailability();
                StatusText.Text = agentAssistantSaved
                    ? $"Agent завершил запрос. Workspace: {_agentWorkspacePath}"
                    : "Agent завершил запрос, но ответ не удалось сохранить.";
                return;
            }

            // Заглушка ответа ещё не содержит текста и не должна попасть в контекст.
            ContextPreparationResult contextResult =
                await _contextManager.PrepareAsync(
                    _chatHistory.GetRange(0, assistantMessageIndex),
                    _contextBudget,
                    generationCancellation.Token);

            if (!contextResult.IsSuccessful)
            {
                string error = contextResult.Error ??
                    "Не удалось подготовить контекст.";

                RemoveAssistantMessage(
                    assistantMessageIndex,
                    "\n[ОШИБКА КОНТЕКСТА]\n" + error + "\n\n");

                StatusText.Text =
                    $"Контекст не помещается. " +
                    $"{contextResult.PromptTokens} / " +
                    $"{contextResult.AvailablePromptTokens} токенов.";

                return;
            }

            StatusText.Text = "Модель генерирует ответ...";
            _generationStats.Remove(assistantMessageIndex);
            var reasoningBuilder = new StringBuilder();

            await foreach (InferenceStreamUpdate update in
                _apiClient.CompleteStreamingWithStatsAsync(
                    _serverAddress,
                    _apiModelId,
                    contextResult.Messages,
                    _contextBudget.ReservedOutputTokens,
                    generationCancellation.Token))
            {
                // Модели с размышлением присылают текст размышления отдельным полем.
                if (!string.IsNullOrEmpty(update.Reasoning))
                {
                    reasoningBuilder.Append(update.Reasoning);
                    if (answerBuilder.Length == 0)
                        UpdateLiveAssistantPlaceholder(assistantMessageIndex, "Размышление...");
                }

                // Скорость и токены — только из timings llama-server, без оценки по символам.
                if (update.Timings is { } timings &&
                    (timings.PredictedPerSecond > 0 || timings.PredictedTokens > 0))
                {
                    _generationStats.TryGetValue(assistantMessageIndex, out ChatGenerationStats? previous);
                    // Первое событие может дать огромную скорость на долях миллисекунды:
                    // такое значение не показываем, оставляем прежнюю скорость.
                    double? speed = timings.PredictedPerSecond > 0 &&
                        timings.PredictedPerSecond < 10_000 &&
                        timings.PredictedMilliseconds >= 100
                        ? timings.PredictedPerSecond
                        : previous?.TokensPerSecond;
                    bool reasoningPhase = answerBuilder.Length == 0 &&
                        string.IsNullOrEmpty(update.Text) &&
                        reasoningBuilder.Length > 0;
                    ChatGenerationStats stats = new(
                        timings.PredictedTokens > 0 ? timings.PredictedTokens : null,
                        speed,
                        IsComplete: false,
                        IsReasoning: reasoningPhase);
                    _generationStats[assistantMessageIndex] = stats;
                    UpdateLiveGenerationStats(assistantMessageIndex, stats);
                }

                if (string.IsNullOrEmpty(update.Text))
                    continue;

                answerBuilder.Append(update.Text);
                if (_generationStats.TryGetValue(assistantMessageIndex, out ChatGenerationStats? previousStats) &&
                    previousStats.IsReasoning)
                {
                    _generationStats[assistantMessageIndex] = previousStats with { IsReasoning = false };
                }

                _chatHistory[assistantMessageIndex] = _chatHistory[assistantMessageIndex] with
                {
                    Content = answerBuilder.ToString()
                };
                RenderChatMessageText(assistantMessageIndex);
            }

            // Если модель вернула только размышление без отдельного ответа,
            // используем его как ответ (как и в не-потоковом режиме).
            if (answerBuilder.Length == 0 && reasoningBuilder.Length > 0)
                answerBuilder.Append(reasoningBuilder.ToString());

            if (answerBuilder.Length == 0)
            {
                throw new InvalidOperationException(
                    "API завершил поток, но не вернул текст ответа.");
            }

            string answer = answerBuilder.ToString();
            _chatHistory[assistantMessageIndex] = _chatHistory[assistantMessageIndex] with
            {
                Content = answer,
                GenerationStatus = AssistantGenerationStatus.Complete
            };
            MarkGenerationStatsComplete(assistantMessageIndex);
            RenderChatHistory();
            RefreshMessageActionsAfterCompletion(assistantMessageIndex);
            _hasUnsavedConversationChanges = true;
            bool assistantSaved = await PersistAssistantMessageAsync(assistantMessageIndex);
            AppendAgentHistoryTurnAsync(_selectedConversationId.Value, content, answer);
            UpdateConversationActionAvailability();

            if (assistantSaved)
            {
                StatusText.Text =
                    $"Ответ получен. Контекст: " +
                    $"{contextResult.PromptTokens} / " +
                    $"{contextResult.AvailablePromptTokens} токенов. " +
                    $"Исключено сообщений: " +
                    $"{contextResult.DroppedMessageCount}.";
            }
        }
        catch (OperationCanceledException)
            when (generationCancellation.IsCancellationRequested)
        {
            bool assistantSaved = await CompleteAssistantMessageAsync(
                assistantMessageIndex,
                AssistantGenerationStatus.Cancelled,
                content,
                useAgentMode);

            AppendChatNotice("\n\n[ГЕНЕРАЦИЯ ОТМЕНЕНА]\n\n");

            StatusText.Text = assistantSaved
                ? "Генерация ответа отменена."
                : "Генерация отменена; частичный ответ остался в памяти, но не сохранён.";
        }
        catch (GenerationLimitExceededException ex)
        {
            bool assistantSaved = await CompleteAssistantMessageAsync(
                assistantMessageIndex,
                AssistantGenerationStatus.LimitReached,
                content,
                useAgentMode);

            AppendChatNotice(
                $"\n\n[ОТВЕТ ОБОРВАН ПО ЛИМИТУ]\n{ex.Message}\n\n");

            StatusText.Text = assistantSaved
                ? $"Ответ оборван: достигнут лимит {_contextBudget?.ReservedOutputTokens ?? 0} токенов."
                : "Ответ достиг лимита; частичный текст остался в памяти, но не сохранён.";
        }
        catch (Exception ex)
        {
            bool assistantSaved = await CompleteAssistantMessageAsync(
                assistantMessageIndex,
                AssistantGenerationStatus.Failed,
                content,
                useAgentMode);

            AppendChatNotice(
                $"\n\n[{(useAgentMode ? "ОШИБКА AGENT" : "ОШИБКА API")}]\n{ex.Message}\n\n");

            StatusText.Text = assistantSaved
                ? (useAgentMode ? "Не удалось выполнить Agent-запрос." : "Ошибка получения ответа.")
                : "Ошибка генерации; частичный текст остался в памяти, но не сохранён.";
        }
        finally
        {
            if (ReferenceEquals(
                    _generationCancellation,
                    generationCancellation))
            {
                _generationCancellation = null;
            }

            generationCancellation.Dispose();

            SendMessageButton.Content = "Отправить";

            UpdateEngineControls(_engine.State);
            ChatModeComboBox.IsEnabled = _generationCancellation is null &&
                !_isSavingUserMessage &&
                !_isConversationMutationInProgress &&
                !_isLoadingConversation;
            UpdateConversationActionAvailability();

            UpdateEngineControls(_engine.State);
        }
    }

    private bool TryValidateGenerationPrerequisites()
    {
        if (_isLoadingConversation)
        {
            StatusText.Text = "Дождитесь загрузки истории разговора.";
            return false;
        }

        if (_selectedConversationId is null)
        {
            StatusText.Text = "Сначала создайте или выберите разговор.";
            return false;
        }

        if (_serverAddress is null ||
            _apiModelId is null ||
            _contextManager is null ||
            _contextBudget is null ||
            (!IsCloudMode && _activeResourcePlan is not { CanStart: true }))
        {
            StatusText.Text = "Сначала подключи API.";
            return false;
        }

        return true;
    }

    private bool IsChatMessageOperationBusy =>
        _generationCancellation is not null ||
        _isSavingUserMessage ||
        _isConversationMutationInProgress ||
        _isLoadingConversation;

    private int FindPrecedingUserMessageIndex(int assistantIndex)
    {
        for (int i = Math.Min(assistantIndex - 1, _chatHistory.Count - 1); i >= 0; i--)
        {
            if (_chatHistory[i].Role == ChatRole.User)
                return i;
        }

        return -1;
    }

    private void EditUserMessageButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: int index } ||
            index < 0 || index >= _chatHistory.Count ||
            _chatHistory[index].Role != ChatRole.User)
        {
            return;
        }

        if (IsChatMessageOperationBusy)
        {
            StatusText.Text = "Дождитесь завершения текущей операции перед редактированием.";
            return;
        }

        if (_editingUserMessageIndex is not null)
        {
            StatusText.Text = "Сначала сохраните или отмените редактирование.";
            return;
        }

        _editingUserMessageIndex = index;
        RenderChatHistory();
        UpdateConversationActionAvailability();
        StatusText.Text = "Редактирование сообщения: измените текст и нажмите «Сохранить».";
    }

    private void CancelEditUserMessageButton_Click(object sender, RoutedEventArgs e) =>
        CancelUserMessageEdit();

    private void CancelUserMessageEdit()
    {
        if (_editingUserMessageIndex is null)
            return;

        _editingUserMessageIndex = null;
        _editMessageTextBox = null;
        RenderChatHistory();
        UpdateConversationActionAvailability();
        StatusText.Text = "Редактирование отменено.";
    }

    private async void SaveEditedUserMessageButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: int index } || index != _editingUserMessageIndex)
            return;

        await SaveEditedUserMessageAsync();
    }

    private async Task SaveEditedUserMessageAsync()
    {
        if (_editingUserMessageIndex is not { } index ||
            index < 0 || index >= _chatHistory.Count)
        {
            return;
        }

        if (IsChatMessageOperationBusy)
        {
            StatusText.Text = "Дождитесь завершения текущей операции.";
            return;
        }

        string newContent = (_editMessageTextBox?.Text ?? string.Empty).Trim();
        if (newContent.Length == 0)
        {
            StatusText.Text = "Текст сообщения не может быть пустым.";
            return;
        }

        if (string.Equals(newContent, _chatHistory[index].Content.Trim(), StringComparison.Ordinal))
        {
            CancelUserMessageEdit();
            StatusText.Text = "Текст сообщения не изменился.";
            return;
        }

        if (!TryValidateGenerationPrerequisites())
            return;

        await RewriteHistoryAndGenerateAsync(index, newContent);
    }

    private async void RegenerateAssistantMessageButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: int index } ||
            index < 0 || index >= _chatHistory.Count)
        {
            return;
        }

        ChatMessage target = _chatHistory[index];
        int userIndex = target.Role switch
        {
            ChatRole.Assistant => FindPrecedingUserMessageIndex(index),
            ChatRole.User => index,
            _ => -1
        };
        if (userIndex < 0)
        {
            StatusText.Text = "Не найден запрос пользователя для повторной генерации.";
            return;
        }

        if (_editingUserMessageIndex is not null)
        {
            StatusText.Text = "Сначала сохраните или отмените редактирование сообщения.";
            return;
        }

        if (IsChatMessageOperationBusy)
        {
            StatusText.Text = "Дождитесь завершения текущей операции перед повторной генерацией.";
            return;
        }

        if (!TryValidateGenerationPrerequisites())
            return;

        await RewriteHistoryAndGenerateAsync(userIndex, editedContent: null);
    }

    private async Task RewriteHistoryAndGenerateAsync(int userIndex, string? editedContent)
    {
        if (_persistedMessageCount < _chatHistory.Count &&
            !await PersistPendingMessagesAsync())
        {
            StatusText.Text = "Не удалось сохранить предыдущие сообщения. Операция отменена.";
            return;
        }

        _isConversationMutationInProgress = true;
        UpdateConversationActionAvailability();
        bool rewritten;
        try
        {
            rewritten = await RewriteChatHistoryCoreAsync(userIndex, editedContent);
        }
        finally
        {
            _isConversationMutationInProgress = false;
            UpdateConversationActionAvailability();
        }

        if (!rewritten)
            return;

        await GenerateAssistantResponseAsync(userIndex, IsAgentMode);
    }

    /// <summary>
    /// Атомарно меняет историю в SQLite (правка сообщения или удаление ветки после
    /// запроса) вместе с историей Agent, затем повторяет это в памяти.
    /// </summary>
    private async Task<bool> RewriteChatHistoryCoreAsync(int userIndex, string? editedContent)
    {
        if (_selectedConversationId is not { } conversationId ||
            userIndex < 0 || userIndex >= _chatHistory.Count ||
            _chatHistory[userIndex] is not { Role: ChatRole.User, Id: { } userMessageId, SequenceNumber: { } userSequence })
        {
            StatusText.Text = "Сообщение недоступно для изменения.";
            return false;
        }

        bool isEdit = editedContent is not null;
        List<AgentMessage>? truncatedHistory = null;
        string? agentHistoryJson = null;
        if (_agentHistories.TryGetValue(conversationId, out List<AgentMessage>? existingHistory))
        {
            truncatedHistory = TruncateAgentHistory(existingHistory, userIndex);
            List<ChatMessage> truncatedChat = _chatHistory
                .Take(userIndex + 1)
                .Select((message, position) => isEdit && position == userIndex
                    ? message with { Content = editedContent! }
                    : message)
                .ToList();
            agentHistoryJson = AgentHistoryDocument.CreateJson(truncatedHistory, truncatedChat);
        }

        try
        {
            if (isEdit)
            {
                await _conversationRepository.UpdateUserMessageAsync(
                    conversationId,
                    userMessageId,
                    editedContent!,
                    agentHistoryJson,
                    _windowClosingCancellation.Token);
            }
            else
            {
                await _conversationRepository.RemoveMessagesAfterAsync(
                    conversationId,
                    userSequence,
                    agentHistoryJson,
                    _windowClosingCancellation.Token);
            }
        }
        catch (OperationCanceledException) when (_windowClosingCancellation.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex)
        {
            if (_windowClosingCancellation.IsCancellationRequested)
                return false;
            StatusText.Text = isEdit
                ? "Не удалось сохранить изменения сообщения."
                : "Не удалось удалить старый ответ.";
            ShowConversationStorageError(
                isEdit ? "Не удалось изменить сообщение" : "Не удалось подготовить повторную генерацию",
                ex);
            return false;
        }

        ChatMessage userMessage = _chatHistory[userIndex];
        if (isEdit)
            userMessage = userMessage with { Content = editedContent! };
        if (_chatHistory.Count > userIndex + 1)
            _chatHistory.RemoveRange(userIndex + 1, _chatHistory.Count - (userIndex + 1));
        _chatHistory[userIndex] = userMessage;
        foreach (int key in _generationStats.Keys.Where(key => key > userIndex).ToArray())
            _generationStats.Remove(key);
        if (truncatedHistory is not null)
            _agentHistories[conversationId] = SanitizeAgentHistory(truncatedHistory);
        _persistedMessageCount = _chatHistory.Count;
        _hasUnsavedConversationChanges = false;
        _editingUserMessageIndex = null;
        _editMessageTextBox = null;
        RenderChatHistory();
        UpdateAgentContextUsage();
        StatusText.Text = isEdit
            ? "Сообщение изменено. Запуск генерации нового ответа..."
            : "Повторная генерация ответа...";
        return true;
    }

    /// <summary>
    /// Отбрасывает из истории Agent шаг редактируемого запроса и все следующие шаги.
    /// Шаги сопоставляются с сообщениями пользователя чата по тексту и порядку:
    /// пропущенные ранее шаги не сдвигают границу.
    /// </summary>
    private List<AgentMessage> TruncateAgentHistory(IReadOnlyList<AgentMessage> history, int userIndex)
    {
        List<string> chatUsers = _chatHistory
            .Where(message => message.Role == ChatRole.User)
            .Select(message => message.Content)
            .ToList();
        int target = 0;
        for (int i = 0; i <= userIndex && i < _chatHistory.Count; i++)
        {
            if (_chatHistory[i].Role == ChatRole.User)
                target++;
        }
        target--;

        var result = new List<AgentMessage>(history);
        int nextChat = 0;
        for (int i = 0; i < result.Count; i++)
        {
            if (result[i].Role != AgentMessageRole.User)
                continue;

            string historyContent = result[i].Content ?? string.Empty;
            int matched = -1;
            while (nextChat < chatUsers.Count)
            {
                if (string.Equals(chatUsers[nextChat], historyContent, StringComparison.Ordinal))
                {
                    matched = nextChat;
                    nextChat++;
                    break;
                }
                nextChat++;
            }

            // Шаг относится к редактируемому запросу, к более позднему запросу
            // или не найден в чате: его и всё после него убираем.
            if (matched < 0 || matched >= target)
            {
                result.RemoveRange(i, result.Count - i);
                break;
            }
        }

        return result;
    }

    /// <summary>
    /// Записывает итог генерации (отмена, лимит, ошибка) в сообщение ассистента
    /// и сохраняет его, если текст уже частично получен.
    /// </summary>
    private async Task<bool> CompleteAssistantMessageAsync(
        int messageIndex,
        AssistantGenerationStatus status,
        string userContent,
        bool skipAgentHistory)
    {
        ChatMessage message = _chatHistory[messageIndex] with
        {
            GenerationStatus = status
        };

        if (message.Content.Length == 0)
        {
            _chatHistory.RemoveAt(messageIndex);
            _generationStats.Remove(messageIndex);
            RenderChatHistory();
            return true;
        }

        _chatHistory[messageIndex] = message;
        MarkGenerationStatsComplete(messageIndex);
        RenderChatHistory();
        RefreshMessageActionsAfterCompletion(messageIndex);
        _hasUnsavedConversationChanges = true;
        bool saved = await PersistAssistantMessageAsync(messageIndex);
        if (!skipAgentHistory && _selectedConversationId is { } conversationId)
            AppendAgentHistoryTurnAsync(conversationId, userContent, message.Content);
        UpdateConversationActionAvailability();
        return saved;
    }

    private async Task<bool> PersistAssistantMessageAsync(int messageIndex)
    {
        if (_selectedConversationId is null || messageIndex < _persistedMessageCount)
            return true;

        ChatMessage message = _chatHistory[messageIndex];
        AssistantGenerationStatus status = message.GenerationStatus is { } current &&
            current != AssistantGenerationStatus.InProgress
            ? current
            : AssistantGenerationStatus.Complete;
        try
        {
            StoredChatMessage saved = await _conversationRepository.AddMessageAsync(
                _selectedConversationId.Value,
                message.Role,
                message.Content,
                status,
                message.Attachments,
                cancellationToken: _windowClosingCancellation.Token);
            _chatHistory[messageIndex] = message with
            {
                Id = saved.Id,
                SequenceNumber = saved.SequenceNumber,
                CreatedAt = saved.CreatedAt
            };
            _persistedMessageCount++;
            _hasUnsavedConversationChanges = false;
            return true;
        }
        catch (Exception ex)
        {
            StatusText.Text = "Ответ получен, но не сохранён. Он остался в памяти; используйте «Домой» и выберите «Сохранить», чтобы повторить запись.";
            ShowConversationStorageError("Не удалось сохранить ответ ассистента", ex);
            return false;
        }
    }

    /// <summary>
    /// Убирает из истории сообщение ассистента, которое не получило текста.
    /// Нужно при отмене и ошибках: пустая запись не должна попасть в SQLite.
    /// </summary>
    private void RemoveAssistantMessage(int index, string notice)
    {
        if (index >= 0 && index < _chatHistory.Count &&
            _chatHistory[index].Content.Length == 0)
        {
            _chatHistory.RemoveAt(index);
            _generationStats.Remove(index);
        }

        RenderChatHistory();
        AppendChatNotice(notice);
    }

    private void AppendChatNotice(string text)
    {
        if (string.IsNullOrEmpty(text))
            return;

        ChatHistoryView.Document.Blocks.Add(new Paragraph(new Run(text))
        {
            Margin = new Thickness(0)
        });
        _lastMessageParagraph = null;
        ChatHistoryView.ScrollToEnd();
    }

    private void ResetChatHistoryView()
    {
        ChatHistoryView.Document.Blocks.Clear();
        _lastMessageParagraph = null;
        _lastStatsRun = null;
        _lastCopyButton = null;
        _lastRegenerateButton = null;
        _editMessageTextBox = null;
    }

    /// <summary>
    /// Переводит ошибку Agent в понятный текст. Ошибку не скрывает:
    /// техническая подробность остаётся в сообщении (в сокращённом виде).
    /// </summary>
    private static string DescribeAgentRunFailure(AgentRunResult agentResult)
    {
        string details = (agentResult.Error ?? string.Empty).Trim();
        if (details.Length == 0)
        {
            details = agentResult.Status == AgentRunStatus.IterationLimitReached
                ? "Достигнут лимит шагов Agent. Выполненные действия сохранены в контексте."
                : "Agent не смог завершить запрос.";
            return "[ОШИБКА AGENT]\n" + details;
        }

        if (IsGpuOutOfMemory(details))
        {
            return "[ОШИБКА: НЕ ХВАТИЛО ПАМЯТИ GPU]\n" +
                "Модель не смогла продолжить ответ: не хватает памяти видеокарты (Vulkan).\n" +
                "Уже выполненные действия сохранены. Уменьшите разрешение или число шагов, " +
                "закройте другие программы, использующие GPU, перезапустите llama-server " +
                "и повторите запрос.\n\n" +
                "Техническая ошибка: " + ClipText(details, 600);
        }

        return "[ОШИБКА AGENT]\n" + ClipText(details, 2_000);
    }

    private static bool IsGpuOutOfMemory(string text)
    {
        string[] markers =
        {
            "erroroutofdevicememory",
            "allocatememory",
            "outofdevicememory",
            "out of memory",
            "vk::device",
            "failed to allocate",
            "cuda error: out of memory"
        };

        foreach (string marker in markers)
        {
            if (text.Contains(marker, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private static string ClipText(string text, int maxLength) =>
        text.Length <= maxLength ? text : text[..maxLength] + "...";

    /// <summary>Показывает всю историю из коллекции сообщений. Старые блоки заменяются, поэтому повторов нет.</summary>
    private void RenderChatHistory()
    {
        _historyRenderWidth = ChatHistoryView.ActualWidth;
        _chatDisplay.Clear();
        _chatDisplay.AddRange(_chatHistory);
        ResetChatHistoryView();

        Dictionary<Guid, IReadOnlyList<AgentMessage>> toolSteps = BuildToolSteps();
        for (int index = 0; index < _chatHistory.Count; index++)
        {
            ChatMessage message = _chatHistory[index];
            RenderChatMessage(message, index);

            if (message.Role == ChatRole.User &&
                message.Id is { } userId &&
                toolSteps.TryGetValue(userId, out IReadOnlyList<AgentMessage>? steps))
            {
                AppendAgentToolSteps(steps);
            }
        }

        ChatHistoryView.ScrollToEnd();
    }

    /// <summary>
    /// Ширина истории изменилась (окно, панель): карточки запросов
    /// получают новую ширину. Пока ответ генерируется, перерисовку не делаем.
    /// </summary>
    private void ChatHistoryView_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        double width = e.NewSize.Width;
        if (_chatHistory.Count == 0 || Math.Abs(width - _historyRenderWidth) < 24)
            return;

        bool isGenerating = _chatHistory.Any(message =>
            message.Role == ChatRole.Assistant &&
            message.GenerationStatus == AssistantGenerationStatus.InProgress);
        if (isGenerating)
            return;

        RenderChatHistory();
    }

    /// <summary>
    /// Находит tool-цепочки Agent по Id сообщения пользователя. Данные берутся
    /// из истории Agent, поэтому в сообщениях чата они не дублируются.
    /// </summary>
    private Dictionary<Guid, IReadOnlyList<AgentMessage>> BuildToolSteps()
    {
        var toolSteps = new Dictionary<Guid, IReadOnlyList<AgentMessage>>();
        if (_selectedConversationId is null ||
            !_agentHistories.TryGetValue(_selectedConversationId.Value, out List<AgentMessage>? history) ||
            history.Count == 0)
        {
            return toolSteps;
        }

        foreach (AgentHistoryFragment fragment in AgentHistoryDocument.CollectFragments(history, _chatHistory))
            toolSteps[fragment.UserMessageId] = fragment.Messages;

        return toolSteps;
    }

    /// <summary>Один tool-вызов Agent вместе с его результатом.</summary>
    private sealed record ToolStep(AgentToolCall Call, AgentMessage? Result);

    /// <summary>Добавляет одну сворачиваемую строку со всеми tool-шагами Agent.</summary>
    private void AppendAgentToolSteps(IReadOnlyList<AgentMessage> steps)
    {
        IReadOnlyList<ToolStep> calls = CollectToolSteps(steps);
        if (calls.Count == 0)
            return;

        var list = new StackPanel();
        foreach (ToolStep call in calls)
            list.Children.Add(CreateToolStepExpander(call));

        var group = new Expander
        {
            Header = $"Agent использовал {DescribeToolCount(calls.Count)} · {DescribeGroupStatus(calls)}",
            Foreground = (Brush)FindResource("MutedBrush"),
            FontSize = 12,
            Margin = new Thickness(0, 2, 0, 10),
            Content = list
        };

        ChatHistoryView.Document.Blocks.Add(new BlockUIContainer(group)
        {
            Margin = new Thickness(0, 0, 0, 4)
        });
        ChatHistoryView.ScrollToEnd();
    }

    /// <summary>Начало вызова: шаг сразу появляется в чате со статусом «выполняется».</summary>
    // Коллбэк Agent приходит из фонового потока: изменения WPF выполняются в UI-потоке.
    private void AgentToolStarted(AgentToolCall call) =>
        RunOnUiThread(() => AgentToolStartedCore(call));

    private void AgentToolStartedCore(AgentToolCall call)
    {
        _liveToolSteps.Add(new AgentMessage(AgentMessageRole.Assistant, null, ToolCalls: new[] { call }));
        _liveToolStartedAt[call.Id] = DateTimeOffset.UtcNow;
        App.Logger?.Information($"Agent: инструмент {call.Name} начал выполняться.");

        if (_selectedConversationId is not { } conversationId)
            return;

        _liveToolConversationId ??= conversationId;
        if (conversationId != _liveToolConversationId)
            return;

        RenderLiveToolSteps();

        // Ждём первый кадр с «⏳ выполняется»: быстрый инструмент заканчивается
        // раньше, чем WPF успевает показать начатое состояние.
        _liveToolFinishPendingRender = false;
        _liveToolRunningFramePending = true;
        CompositionTarget.Rendering -= OnLiveToolFrameRendered;
        CompositionTarget.Rendering += OnLiveToolFrameRendered;
    }

    /// <summary>
    /// Первый кадр после старта инструмента уже содержит статус «выполняется».
    /// Результат, пришедший раньше этого кадра, показывается сразу после него.
    /// </summary>
    private void OnLiveToolFrameRendered(object? sender, EventArgs e)
    {
        CompositionTarget.Rendering -= OnLiveToolFrameRendered;
        _liveToolRunningFramePending = false;

        if (!_liveToolFinishPendingRender)
            return;

        _liveToolFinishPendingRender = false;
        App.Logger?.Information("Agent: статус «выполняется» отрисован, показываю результат.");
        RenderLiveToolSteps();
    }

    /// <summary>Завершение вызова: перестраивает группу с реальным результатом (или ошибкой).</summary>
    private void AgentToolFinished(AgentToolResult result) =>
        RunOnUiThread(() => AgentToolFinishedCore(result));

    /// <summary>Обновляет чат в UI-потоке; ошибка UI не должна прерывать запуск Agent.</summary>
    private void RunOnUiThread(Action update)
    {
        if (Dispatcher.HasShutdownStarted)
            return;

        try
        {
            Dispatcher.Invoke(update);
        }
        catch (Exception ex) when (ex is InvalidOperationException or TaskCanceledException)
        {
            App.Logger?.Warning($"Не удалось обновить шаги Agent в чате: {ex.Message}");
        }
    }

    /// <summary>Завершение вызова: добавляет результат и перестраивает группу в чате.</summary>
    private void AgentToolFinishedCore(AgentToolResult result)
    {
        AgentMessage message = new AgentMessage(
            AgentMessageRole.Tool,
            result.Content,
            Name: result.ToolName,
            ToolCallId: result.ToolCallId,
            IsSuccess: result.IsSuccess,
            FullContent: result.FullContent);
        _liveToolSteps.Add(message);

        string outcome = result.IsSuccess ? "успешно" : "ошибка";
        string duration = string.Empty;
        if (_liveToolStartedAt.TryGetValue(result.ToolCallId, out DateTimeOffset startedAt))
        {
            duration = ", время выполнения " + DescribeElapsed(startedAt) + ".";
            _liveToolStartedAt.Remove(result.ToolCallId);
        }

        App.Logger?.Information($"Agent: инструмент {result.ToolName} завершён ({outcome}){duration}");

        if (_selectedConversationId != _liveToolConversationId)
            return;

        // Инструмент закончился до первого кадра: результат показываем после кадра
        // со статусом «выполняется», чтобы промежуточное состояние было видно.
        if (_liveToolRunningFramePending)
        {
            _liveToolFinishPendingRender = true;
            return;
        }

        RenderLiveToolSteps();
    }

    /// <summary>Длительность выполнения инструмента словами, например «1,8 с».</summary>
    private static string DescribeElapsed(DateTimeOffset startedAt)
    {
        TimeSpan elapsed = DateTimeOffset.UtcNow - startedAt;
        return elapsed.TotalSeconds < 1
            ? $"{elapsed.TotalMilliseconds:F0} мс"
            : $"{elapsed.TotalSeconds:F1} с";
    }

    /// <summary>
    /// Перестраивает живую группу перед ещё пустым ответом assistant текущего запуска.
    /// Новый BlockUIContainer заставляет FlowDocument пересчитать разметку, поэтому
    /// «выполняется» виден сразу, а не только после полной перерисовки истории.
    /// </summary>
    private void RenderLiveToolSteps()
    {
        if (ChatHistoryView.Document is not { } document)
            return;

        BlockCollection blocks = document.Blocks;
        if (_liveToolContainer is not null)
        {
            if (blocks.Contains(_liveToolContainer))
                blocks.Remove(_liveToolContainer);
            _liveToolContainer = null;
        }

        IReadOnlyList<ToolStep> steps = CollectToolSteps(_liveToolSteps);
        if (steps.Count == 0)
            return;

        var list = new StackPanel();
        foreach (ToolStep step in steps)
            list.Children.Add(CreateToolStepExpander(step));

        var group = new Expander
        {
            Header = $"Agent использовал {DescribeToolCount(steps.Count)} · {DescribeGroupStatus(steps)}",
            Foreground = (Brush)FindResource("MutedBrush"),
            FontSize = 12,
            Margin = new Thickness(0, 2, 0, 10),
            Content = list
        };

        var container = new BlockUIContainer(group)
        {
            Margin = new Thickness(0, 0, 0, 4)
        };

        if (blocks.LastBlock is { } lastBlock)
            blocks.InsertBefore(lastBlock, container);
        else
            blocks.Add(container);

        _liveToolContainer = container;
        ChatHistoryView.UpdateLayout();
        ChatHistoryView.ScrollToEnd();
    }

    /// <summary>Сбрасывает живую цепочку: после сохранения история берётся из _agentHistories.</summary>
    private void ResetLiveToolSteps()
    {
        _liveToolSteps.Clear();
        _liveToolStartedAt.Clear();
        _liveToolConversationId = null;
        _liveToolContainer = null;
        CompositionTarget.Rendering -= OnLiveToolFrameRendered;
        _liveToolRunningFramePending = false;
        _liveToolFinishPendingRender = false;
    }

    /// <summary>Собирает вызовы и результаты в порядке шагов истории Agent.</summary>
    private static IReadOnlyList<ToolStep> CollectToolSteps(IReadOnlyList<AgentMessage> steps)
    {
        var results = new Dictionary<string, AgentMessage>(StringComparer.Ordinal);
        foreach (AgentMessage? step in steps)
        {
            if (step is not null &&
                step.Role == AgentMessageRole.Tool &&
                !string.IsNullOrWhiteSpace(step.ToolCallId) &&
                !results.ContainsKey(step.ToolCallId))
            {
                results[step.ToolCallId] = step;
            }
        }

        var calls = new List<ToolStep>();
        foreach (AgentMessage? step in steps)
        {
            if (step is null ||
                step.Role != AgentMessageRole.Assistant ||
                step.ToolCalls is not { Count: > 0 } stepCalls)
            {
                continue;
            }

            foreach (AgentToolCall? call in stepCalls)
            {
                if (call is null || string.IsNullOrWhiteSpace(call.Name))
                    continue;

                AgentMessage? result = results.TryGetValue(call.Id, out AgentMessage? found) ? found : null;
                calls.Add(new ToolStep(call, result));
            }
        }

        return calls;
    }

    /// <summary>Согласует слово «инструмент» с числом.</summary>
    private static string DescribeToolCount(int count)
    {
        int lastTwo = count % 100;
        int last = count % 10;
        string word = lastTwo is >= 11 and <= 14
            ? "инструментов"
            : last == 1 ? "инструмент" : last is >= 2 and <= 4 ? "инструмента" : "инструментов";

        return $"{count} {word}";
    }

    private static string DescribeGroupStatus(IReadOnlyList<ToolStep> calls)
    {
        // «⏳» — видимый признак, что группа ещё не завершена.
        if (calls.Any(call => call.Result is null))
            return "⏳ выполняется";

        return calls.Any(call => call.Result?.IsSuccess == false) ? "есть ошибки" : "завершено";
    }

    private static string DescribeToolStatus(ToolStep call) =>
        call.Result is null
            ? "⏳ выполняется"
            : call.Result.IsSuccess == false ? "ошибка" : "завершён";

    /// <summary>Сворачиваемый блок инструмента: аргументы и полный результат.</summary>
    private Expander CreateToolStepExpander(ToolStep call)
    {
        bool failed = call.Result?.IsSuccess == false;
        var content = new StackPanel { Margin = new Thickness(0, 4, 0, 0) };
        content.Children.Add(CreateToolDetailsSection("Аргументы", FormatToolArguments(call.Call.ArgumentsJson), false));

        if (call.Result is null)
        {
            content.Children.Add(CreateToolDetailsSection("Результат", "(инструмент ещё выполняется)", false));
        }
        else
        {
            // Показываем полный результат из истории; Content — только версия для контекста модели.
            content.Children.Add(CreateToolDetailsSection(
                failed ? "Результат · ошибка" : "Результат",
                FormatToolResult(call.Result.FullContent ?? call.Result.Content),
                failed));
        }

        return new Expander
        {
            Header = $"{call.Call.Name} · {DescribeToolStatus(call)}",
            Foreground = failed ? Brushes.Firebrick : (Brush)FindResource("TextBrush"),
            FontSize = 12,
            Margin = new Thickness(0, 2, 0, 0),
            Content = content
        };
    }

    /// <summary>Заголовок раздела и текст с переносами и прокруткой для больших данных.</summary>
    private FrameworkElement CreateToolDetailsSection(string title, string text, bool isError)
    {
        var panel = new StackPanel { Margin = new Thickness(0, 4, 0, 4) };

        panel.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = isError ? Brushes.Firebrick : (Brush)FindResource("MutedBrush"),
            Margin = new Thickness(0, 0, 0, 2)
        });

        panel.Children.Add(new ScrollViewer
        {
            MaxHeight = 280,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = new TextBlock
            {
                Text = text,
                FontFamily = new FontFamily("Consolas"),
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Foreground = (Brush)FindResource("TextBrush")
            }
        });

        return panel;
    }

    private static readonly JsonSerializerOptions PrettyJsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>Аргументы без сокращений: по одному полю в строке.</summary>
    private static string FormatToolArguments(string? argumentsJson)
    {
        if (string.IsNullOrWhiteSpace(argumentsJson))
            return "(не переданы)";

        try
        {
            JsonNode? node = JsonNode.Parse(argumentsJson);
            if (node is JsonObject fields && fields.Count > 0)
            {
                var lines = new List<string>(fields.Count);
                foreach ((string name, JsonNode? value) in fields)
                    lines.Add($"{name}: {FormatJsonValue(value)}");

                return string.Join('\n', lines);
            }

            return node?.ToJsonString(PrettyJsonOptions) ?? argumentsJson;
        }
        catch (JsonException)
        {
            return argumentsJson;
        }
    }

    private static string FormatJsonValue(JsonNode? value)
    {
        if (value is null)
            return "null";

        if (value is JsonValue scalar && scalar.TryGetValue<string>(out string? text))
            return text;

        return value.ToJsonString(PrettyJsonOptions);
    }

    /// <summary>Результат без сокращений: JSON с отступами, остальной текст как есть.</summary>
    private static string FormatToolResult(string? content)
    {
        if (string.IsNullOrWhiteSpace(content))
            return "(пусто)";

        string trimmed = content.Trim();
        if (trimmed.StartsWith('{') || trimmed.StartsWith('['))
        {
            try
            {
                JsonNode? node = JsonNode.Parse(trimmed);
                if (node is not null)
                    return node.ToJsonString(PrettyJsonOptions);
            }
            catch (JsonException)
            {
                // Это не JSON: показываем исходный текст.
            }
        }

        return content;
    }

    /// <summary>Показывает одно сообщение и его вложения.</summary>
    private void RenderChatMessage(ChatMessage message, int index)
    {
        if (message.Role == ChatRole.User && _editingUserMessageIndex == index)
        {
            _lastMessageParagraph = null;
            AppendUserMessageEditor(message, index);
        }
        else if (message.Role == ChatRole.User)
        {
            // Запрос пользователя — округлая карточка с кнопками внутри.
            _lastMessageParagraph = null;
            var renderer = new ChatMarkdownRenderer(this);
            ChatHistoryView.Document.Blocks.Add(renderer.CreateUserMessageCard(
                message.Content,
                BuildUserMessageActions(message, index),
                GetChatCardWidth()));
        }
        else if (message.Role == ChatRole.Assistant &&
                 message.GenerationStatus == AssistantGenerationStatus.InProgress)
        {
            // Потоковый ответ: простой абзац, который обновляется на каждом фрагменте.
            var paragraph = new Paragraph { Margin = new Thickness(0) };
            paragraph.Inlines.Add(new Run(FormatChatMessage(message)));
            Run? statsRun = null;
            _generationStats.TryGetValue(index, out ChatGenerationStats? stats);
            statsRun = AppendGenerationStatsInline(paragraph, stats);

            ChatHistoryView.Document.Blocks.Add(paragraph);
            _lastMessageParagraph = paragraph;
            if (index == _chatHistory.Count - 1)
                _lastStatsRun = statsRun;
        }
        else
        {
            // Готовая история форматируется как в ChatGPT: код, заголовки, списки, ссылки.
            var renderer = new ChatMarkdownRenderer(this);
            Paragraph statsParagraph = renderer.AppendMessage(
                ChatHistoryView.Document,
                FormatRoleLabel(message),
                message.Content);
            Run? statsRun = null;
            if (message.Role == ChatRole.Assistant)
            {
                _generationStats.TryGetValue(index, out ChatGenerationStats? stats);
                statsRun = AppendGenerationStatsInline(statsParagraph, stats);
            }

            _lastMessageParagraph = statsParagraph;
            if (index == _chatHistory.Count - 1)
                _lastStatsRun = statsRun;
        }

        if (message.Attachments is { Count: > 0 } attachments)
            AppendChatAttachments(attachments, index);

        if (message.Role == ChatRole.Assistant)
            AppendAssistantMessageActions(message, index);
    }

    /// <summary>Ширина текста в карточке сообщения при текущем размере окна.</summary>
    private double GetChatCardWidth()
    {
        double width = ChatHistoryView.ActualWidth;
        if (width <= 0)
            width = 720;
        return Math.Max(240, width - 64);
    }

    /// <summary>Компактные кнопки запроса пользователя: они стоят внутри карточки.</summary>
    private FrameworkElement BuildUserMessageActions(ChatMessage message, int index)
    {
        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };

        var copyButton = CreateCompactActionButton(
            "Копировать",
            "Скопировать текст сообщения");
        copyButton.Tag = index;
        copyButton.Margin = new Thickness(0, 0, 6, 0);
        copyButton.Click += CopyAssistantMessageButton_Click;
        row.Children.Add(copyButton);

        var editButton = CreateCompactActionButton(
            "Изменить",
            "Редактировать сообщение и сгенерировать новый ответ");
        editButton.Tag = index;
        editButton.Margin = new Thickness(0);
        editButton.Click += EditUserMessageButton_Click;
        row.Children.Add(editButton);

        // Если ответа на запрос нет (например, генерацию отменили до текста),
        // у сообщения пользователя есть кнопка повторной генерации.
        if (index == _chatHistory.Count - 1)
        {
            var regenerateButton = CreateCompactActionButton(
                "Повторить",
                "Сгенерировать ответ на этот запрос");
            regenerateButton.Tag = index;
            regenerateButton.Margin = new Thickness(0);
            regenerateButton.Click += RegenerateAssistantMessageButton_Click;
            row.Children.Add(regenerateButton);
        }

        return row;
    }

    private Button CreateCompactActionButton(string text, string toolTip) =>
        new()
        {
            Content = text,
            FontSize = 11,
            Padding = new Thickness(8, 2, 8, 2),
            MinHeight = 0,
            MinWidth = 0,
            Height = 22,
            Background = (Brush)FindResource("SurfaceRaisedBrush"),
            Foreground = (Brush)FindResource("MutedBrush"),
            BorderBrush = (Brush)FindResource("BorderBrush"),
            ToolTip = toolTip
        };

    /// <summary>Встроенный редактор сообщения пользователя: текст, «Сохранить» и «Отмена».</summary>
    private void AppendUserMessageEditor(ChatMessage message, int index)
    {
        var panel = new StackPanel();

        panel.Children.Add(new TextBlock
        {
            Text = "Ваше сообщение",
            Foreground = (Brush)FindResource("MutedBrush"),
            FontSize = 11,
            Margin = new Thickness(0, 0, 0, 6)
        });

        var textBox = new TextBox
        {
            Text = message.Content,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            MinHeight = 60,
            MaxHeight = 260,
            Padding = new Thickness(8),
            Background = (Brush)FindResource("InputBrush"),
            Foreground = (Brush)FindResource("TextBrush"),
            BorderBrush = (Brush)FindResource("BorderBrush"),
            CaretBrush = (Brush)FindResource("TextBrush"),
            SelectionBrush = (Brush)FindResource("AccentBrush")
        };
        _editMessageTextBox = textBox;
        panel.Children.Add(textBox);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 6, 0, 0)
        };
        var saveButton = CreateCompactActionButton(
            "Сохранить",
            "Сохранить изменения и сгенерировать новый ответ (Ctrl+Enter)");
        saveButton.Tag = index;
        saveButton.Click += SaveEditedUserMessageButton_Click;
        buttons.Children.Add(saveButton);
        var cancelButton = CreateCompactActionButton("Отмена", "Отменить редактирование (Esc)");
        cancelButton.Margin = new Thickness(0);
        cancelButton.Click += CancelEditUserMessageButton_Click;
        buttons.Children.Add(cancelButton);
        panel.Children.Add(buttons);

        textBox.KeyDown += async (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                CancelUserMessageEdit();
            }
            else if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.Control)
            {
                e.Handled = true;
                await SaveEditedUserMessageAsync();
            }
        };

        ChatHistoryView.Document.Blocks.Add(new BlockUIContainer(panel)
        {
            Margin = new Thickness(0, 0, 0, 10)
        });

        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (ReferenceEquals(_editMessageTextBox, textBox) && textBox.IsLoaded)
            {
                textBox.Focus();
                textBox.CaretIndex = textBox.Text.Length;
                textBox.BringIntoView();
            }
        }), System.Windows.Threading.DispatcherPriority.Input);
    }

    /// <summary>
    /// Компактные кнопки под ответом ассистента: копирование полного текста
    /// без служебных данных и повторная генерация.
    /// </summary>
    private void AppendAssistantMessageActions(ChatMessage message, int index)
    {
        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };

        var copyButton = CreateCompactActionButton(
            "Копировать",
            "Скопировать полный текст ответа");
        copyButton.Tag = index;
        copyButton.Margin = new Thickness(0, 0, 6, 0);
        copyButton.Visibility = message.Content.Length > 0 &&
            message.GenerationStatus != AssistantGenerationStatus.InProgress
            ? Visibility.Visible
            : Visibility.Collapsed;
        copyButton.Click += CopyAssistantMessageButton_Click;
        _lastCopyButton = copyButton;
        row.Children.Add(copyButton);

        var regenerateButton = CreateCompactActionButton(
            "Повторить",
            "Сгенерировать новый ответ на этот запрос");
        regenerateButton.Tag = index;
        regenerateButton.Margin = new Thickness(0);
        regenerateButton.Visibility = message.Content.Length > 0 &&
            message.GenerationStatus != AssistantGenerationStatus.InProgress &&
            FindPrecedingUserMessageIndex(index) >= 0
            ? Visibility.Visible
            : Visibility.Collapsed;
        regenerateButton.Click += RegenerateAssistantMessageButton_Click;
        _lastRegenerateButton = regenerateButton;
        row.Children.Add(regenerateButton);

        // Отрицательный отступ WPF отвергает при русской культуре (запятая в числе),
        // поэтому отступ только положительный.
        ChatHistoryView.Document.Blocks.Add(new BlockUIContainer(row)
        {
            Margin = new Thickness(0, 0, 0, 10)
        });
    }

    private async void CopyAssistantMessageButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: int messageIndex } button ||
            messageIndex < 0 ||
            messageIndex >= _chatHistory.Count)
        {
            return;
        }

        ChatMessage message = _chatHistory[messageIndex];
        if (message.Content.Length == 0)
            return;

        try
        {
            Clipboard.SetText(message.Content);
        }
        catch (Exception ex)
        {
            StatusText.Text = "Не удалось скопировать ответ: " + ex.Message;
            return;
        }

        button.Content = "Скопировано";
        button.IsEnabled = false;
        try
        {
            await Task.Delay(1500, _windowClosingCancellation.Token);
        }
        catch (Exception)
        {
            return;
        }

        if (button.IsLoaded)
        {
            button.Content = "Копировать";
            button.IsEnabled = true;
        }
    }

    /// <summary>Добавляет строку средней скорости в конец абзаца ответа ассистента.</summary>
    private Run? AppendGenerationStatsInline(Paragraph paragraph, ChatGenerationStats? stats)
    {
        string line = stats?.Format() ?? string.Empty;
        if (line.Length == 0)
            return null;

        string prefix = paragraph.Inlines.Count > 0 ? "\n" : string.Empty;
        var run = new Run(prefix + line)
        {
            Foreground = (Brush)FindResource("MutedBrush"),
            FontSize = 11
        };
        paragraph.Inlines.Add(run);
        return run;
    }

    /// <summary>Меняет заглушку пустого ответа на «Размышление...» во время потока.</summary>
    private void UpdateLiveAssistantPlaceholder(int messageIndex, string placeholder)
    {
        if (_lastMessageParagraph is null || messageIndex != _chatHistory.Count - 1)
            return;
        if ((uint)messageIndex >= (uint)_chatHistory.Count)
            return;
        ChatMessage message = _chatHistory[messageIndex];
        if (message.Role != ChatRole.Assistant || message.Content.Length > 0)
            return;
        if (_lastMessageParagraph.Inlines.FirstInline is Run run)
            run.Text = $"{placeholder}\n\n";
    }

    private void UpdateLiveGenerationStats(int messageIndex, ChatGenerationStats? stats)
    {
        if (_lastMessageParagraph is null || messageIndex != _chatHistory.Count - 1)
            return;

        if (_lastStatsRun is not null)
        {
            _lastMessageParagraph.Inlines.Remove(_lastStatsRun);
            _lastStatsRun = null;
        }

        if ((uint)messageIndex < (uint)_chatHistory.Count &&
            _chatHistory[messageIndex].Role == ChatRole.Assistant)
        {
            _lastStatsRun = AppendGenerationStatsInline(_lastMessageParagraph, stats);
        }
    }

    private void MarkGenerationStatsComplete(int messageIndex)
    {
        if (_generationStats.TryGetValue(messageIndex, out ChatGenerationStats? stats))
            _generationStats[messageIndex] = stats.AsComplete();
    }

    /// <summary>После завершения ответа показывает итоговую скорость и кнопку копирования.</summary>
    private void RefreshMessageActionsAfterCompletion(int messageIndex)
    {
        if (messageIndex != _chatHistory.Count - 1 || _lastCopyButton is null)
            return;

        if (_generationStats.TryGetValue(messageIndex, out ChatGenerationStats? stats))
            UpdateLiveGenerationStats(messageIndex, stats);

        if (_chatHistory[messageIndex].Role == ChatRole.Assistant &&
            _chatHistory[messageIndex].Content.Length > 0)
        {
            _lastCopyButton.Visibility = Visibility.Visible;
            if (_lastRegenerateButton is not null &&
                FindPrecedingUserMessageIndex(messageIndex) >= 0)
            {
                _lastRegenerateButton.Visibility = Visibility.Visible;
            }
        }
    }

    /// <summary>Меняет текст последнего сообщения, не перерисовывая всю историю.</summary>
    private void RenderChatMessageText(int index)
    {
        if (index != _chatHistory.Count - 1 ||
            _chatDisplay.Count == 0 ||
            _lastMessageParagraph is null ||
            _chatHistory[index].Attachments is { Count: > 0 })
        {
            RenderChatHistory();
            return;
        }

        // Tool-шаги стоят перед ответом assistant, поэтому последнее
        // отображаемое сообщение — это последнее сообщение чата.
        _chatDisplay[^1] = _chatHistory[index];
        _lastMessageParagraph.Inlines.Clear();
        _lastMessageParagraph.Inlines.Add(new Run(FormatChatMessage(_chatDisplay[^1])));
        _generationStats.TryGetValue(index, out ChatGenerationStats? stats);
        _lastStatsRun = _chatHistory[index].Role == ChatRole.Assistant
            ? AppendGenerationStatsInline(_lastMessageParagraph, stats)
            : null;
        ChatHistoryView.ScrollToEnd();
    }

    private void AppendChatAttachments(
        IReadOnlyList<ChatMessageAttachmentDraft> attachments,
        int messageIndex)
    {
        var panel = new WrapPanel
        {
            Orientation = Orientation.Horizontal
        };

        foreach (ChatMessageAttachmentDraft draft in attachments)
            panel.Children.Add(CreateChatAttachmentElement(
                ChatAttachmentItem.Create(messageIndex, draft)));

        ChatHistoryView.Document.Blocks.Add(new Paragraph(new InlineUIContainer(panel))
        {
            Margin = new Thickness(0, 0, 0, 10)
        });
        ChatHistoryView.ScrollToEnd();
    }

    private FrameworkElement CreateChatAttachmentElement(ChatAttachmentItem item)
    {
        if (item.IsMusic)
            return CreateChatMusicElement(item);

        var stack = new StackPanel();

        if (item.Thumbnail is { } thumbnail)
        {
            stack.Children.Add(new Image
            {
                Source = thumbnail,
                MaxWidth = 240,
                MaxHeight = 180,
                Stretch = Stretch.Uniform
            });
        }

        stack.Children.Add(new TextBlock
        {
            Text = item.Thumbnail is null && !item.IsOpenable
                ? $"{item.FileName}\nФайл недоступен"
                : $"{item.FileName}\n{item.Metadata}",
            Foreground = (Brush)FindResource("MutedBrush"),
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 240,
            Margin = new Thickness(0, 4, 0, 0)
        });

        var border = new Border
        {
            Background = (Brush)FindResource("SurfaceRaisedBrush"),
            BorderBrush = (Brush)FindResource("BorderBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(6),
            Margin = new Thickness(0, 0, 8, 8),
            Cursor = item.IsOpenable ? Cursors.Hand : Cursors.Arrow,
            ToolTip = item.Tooltip +
                "\nНажмите, чтобы открыть файл вложения.",
            Tag = item.FilePath,
            Child = stack
        };
        border.MouseLeftButtonUp += ChatAttachment_MouseLeftButtonUp;
        return border;
    }

    /// <summary>
    /// Плеер музыкального вложения внутри сообщения: Play/Pause, шкала с перемоткой,
    /// текущее и общее время. Управляет общим <see cref="_musicPlayer"/>.
    /// </summary>
    private FrameworkElement CreateChatMusicElement(ChatAttachmentItem item)
    {
        var stack = new StackPanel();

        var title = new TextBlock
        {
            Text = item.FileName,
            Foreground = (Brush)FindResource("MutedBrush"),
            FontSize = 11,
            TextTrimming = TextTrimming.CharacterEllipsis,
            ToolTip = item.Tooltip +
                "\nНажмите, чтобы открыть файл вложения.",
            Cursor = item.IsOpenable ? Cursors.Hand : Cursors.Arrow,
            Tag = item.FilePath
        };
        title.MouseLeftButtonUp += ChatAttachment_MouseLeftButtonUp;
        stack.Children.Add(title);

        if (!item.IsOpenable)
        {
            stack.Children.Add(new TextBlock
            {
                Text = item.Metadata + "\nФайл недоступен",
                Foreground = (Brush)FindResource("MutedBrush"),
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 4, 0, 0)
            });

            return CreateMusicPlayerBorder(stack, item, null);
        }

        var playButton = new Button
        {
            Content = "▶",
            Width = 30,
            MinWidth = 0,
            MinHeight = 0,
            Height = 26,
            Padding = new Thickness(0),
            FontSize = 11,
            ToolTip = "Воспроизвести или поставить на паузу"
        };
        var slider = new Slider
        {
            Width = 150,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 8, 0),
            Minimum = 0,
            Maximum = 1,
            SmallChange = 1,
            LargeChange = 10,
            IsMoveToPointEnabled = true,
            IsEnabled = false
        };
        var timeText = new TextBlock
        {
            Text = "0:00 / 0:00",
            Foreground = (Brush)FindResource("MutedBrush"),
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center,
            MinWidth = 78
        };
        var statusText = new TextBlock
        {
            Foreground = System.Windows.Media.Brushes.Firebrick,
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 300,
            Margin = new Thickness(0, 4, 0, 0),
            Visibility = Visibility.Collapsed
        };

        var controls = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 6, 0, 0)
        };
        controls.Children.Add(playButton);
        controls.Children.Add(slider);
        controls.Children.Add(timeText);
        stack.Children.Add(controls);
        stack.Children.Add(statusText);

        bool isSeeking = false;
        bool updating = false;

        void Refresh()
        {
            if (!_musicPlayer.IsActive(item.FilePath))
            {
                updating = true;
                playButton.Content = "▶";
                slider.Maximum = 1;
                slider.Value = 0;
                slider.IsEnabled = false;
                updating = false;
                timeText.Text = "0:00 / 0:00";
                statusText.Visibility = Visibility.Collapsed;
                return;
            }

            if (_musicPlayer.ErrorMessage is { } error)
            {
                updating = true;
                playButton.Content = "▶";
                slider.IsEnabled = false;
                updating = false;
                timeText.Text = "0:00 / 0:00";
                statusText.Text = error;
                statusText.Visibility = Visibility.Visible;
                return;
            }

            statusText.Visibility = Visibility.Collapsed;
            playButton.Content = _musicPlayer.IsPlaying ? "⏸" : "▶";
            TimeSpan duration = _musicPlayer.Duration;
            TimeSpan position = _musicPlayer.Position;

            updating = true;
            slider.IsEnabled = duration > TimeSpan.Zero;
            slider.Maximum = duration > TimeSpan.Zero ? duration.TotalSeconds : 1;
            if (!isSeeking)
                slider.Value = Math.Min(position.TotalSeconds, slider.Maximum);
            updating = false;

            TimeSpan shownPosition = isSeeking
                ? TimeSpan.FromSeconds(slider.Value)
                : position;
            timeText.Text = ChatMusicPlayer.FormatTime(shownPosition) +
                " / " + ChatMusicPlayer.FormatTime(duration);
        }

        playButton.Click += (_, _) => _musicPlayer.Toggle(item.FilePath);
        slider.PreviewMouseLeftButtonDown += (_, _) => isSeeking = true;
        slider.PreviewMouseLeftButtonUp += (_, _) =>
        {
            if (!isSeeking)
                return;
            isSeeking = false;
            _musicPlayer.Seek(TimeSpan.FromSeconds(slider.Value));
        };
        slider.LostMouseCapture += (_, _) =>
        {
            if (!isSeeking)
                return;
            isSeeking = false;
            _musicPlayer.Seek(TimeSpan.FromSeconds(slider.Value));
        };
        slider.ValueChanged += (_, args) =>
        {
            if (updating || !isSeeking)
                return;
            // Во время перетаскивания показываем выбранное время, перемотка — после отпускания.
            timeText.Text = ChatMusicPlayer.FormatTime(TimeSpan.FromSeconds(args.NewValue)) +
                " / " + ChatMusicPlayer.FormatTime(_musicPlayer.Duration);
        };

        Action listener = Refresh;
        _musicPlayer.AddListener(listener);
        Refresh();

        return CreateMusicPlayerBorder(stack, item, listener);
    }

    /// <summary>
    /// Listener хранится в Tag: плеер держит слушателей слабыми ссылками,
    /// а элемент интерфейса живёт, пока он в документе чата.
    /// </summary>
    private Border CreateMusicPlayerBorder(
        StackPanel stack,
        ChatAttachmentItem item,
        Action? listener) =>
        new()
        {
            Background = (Brush)FindResource("SurfaceRaisedBrush"),
            BorderBrush = (Brush)FindResource("BorderBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8),
            Margin = new Thickness(0, 0, 8, 8),
            ToolTip = item.Tooltip,
            Tag = listener,
            Child = stack
        };

    private void ChatAttachment_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string filePath } ||
            string.IsNullOrWhiteSpace(filePath))
        {
            return;
        }

        if (!File.Exists(filePath))
        {
            StatusText.Text = "Файл вложения недоступен: " + filePath;
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(filePath) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            StatusText.Text = "Не удалось открыть файл вложения: " + ex.Message;
        }
    }

    private async Task SaveSettingsAsync(bool showWarning)
    {
        CaptureSettingsFromControls();
        _localModelCoordinator.StopOtherServerOnStart = _settings.StopOtherServerOnStart;
        UpdateImageGenerationServerOptions();

        try
        {
            await _configurationService.SaveAsync(_settings);
        }
        catch (Exception ex)
        {
            App.Logger?.Error(
                "Не удалось сохранить настройки LAP.",
                ex);

            if (showWarning)
            {
                MessageBox.Show(
                    $"Не удалось сохранить настройки. Изменения могут быть потеряны.\n\n{ex.Message}",
                    "Ошибка сохранения настроек",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
        }
    }

    private void ResourceModeComboBox_SelectionChanged(
        object sender,
        System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (!IsInitialized)
        {
            return;
        }

        ResourceMode selectedMode = GetSelectedResourceMode();
        if (IsResourceConfigurationLocked)
        {
            ResourceModeComboBox.SelectedValue = _previousSelectedResourceMode.ToString();
            return;
        }

        if (_previousSelectedResourceMode == ResourceMode.Manual)
        {
            SaveManualSettingsFromControls();
        }

        _previousSelectedResourceMode = selectedMode;

        ApplyResourceModeUi();
        if (ModelsList.SelectedItem is ModelDescriptor model)
        {
            RecalculateResourcePlan(model);
        }
    }

    private ResourceMode GetSelectedResourceMode()
    {
        return Enum.TryParse<ResourceMode>(ResourceModeComboBox.SelectedValue as string, out var mode)
            ? mode
            : ResourceMode.Automatic;
    }

    private void ApplyResourceModeUi()
    {
        bool manual = GetSelectedResourceMode() == ResourceMode.Manual;
        ContextSizeTextBox.IsReadOnly = !manual;
        GpuLayersTextBox.IsReadOnly = !manual;
        ManualMaxTokensTextBox.IsReadOnly = !manual;

        if (!manual)
        {
            if (_currentResourcePlan is { } plan && plan.Mode == GetSelectedResourceMode())
            {
                ShowPlanValuesInControls(plan);
            }
            else
            {
                ContextSizeTextBox.Clear();
                GpuLayersTextBox.Clear();
                ManualMaxTokensTextBox.Clear();
            }
        }
        else
        {
            ContextSizeTextBox.Text = _settings.ContextSize.ToString(CultureInfo.InvariantCulture);
            GpuLayersTextBox.Text = _settings.GpuLayers.ToString(CultureInfo.InvariantCulture);
            ManualMaxTokensTextBox.Text = _settings.ManualMaxTokens.ToString(CultureInfo.InvariantCulture);
        }
    }

    private ResourcePlan CreateResourcePlan(ResourceSnapshot snapshot, ModelResourceInfo model)
    {
        int? manualContextSize = null;
        int? manualGpuLayers = null;
        int? manualMaxTokens = null;
        if (GetSelectedResourceMode() == ResourceMode.Manual)
        {
            if (!int.TryParse(ContextSizeTextBox.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int contextSize)
                || contextSize <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(contextSize), "ContextSize должен быть положительным.");
            }
            if (!int.TryParse(GpuLayersTextBox.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int gpuLayers)
                || gpuLayers < -1)
            {
                throw new ArgumentOutOfRangeException(nameof(gpuLayers), "GpuLayers должен быть не меньше -1.");
            }
            if (!int.TryParse(ManualMaxTokensTextBox.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int maxTokens)
                || maxTokens <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(maxTokens), "ManualMaxTokens должен быть положительным.");
            }

            manualContextSize = contextSize;
            manualGpuLayers = gpuLayers;
            manualMaxTokens = maxTokens;
            _settings.ContextSize = contextSize;
            _settings.GpuLayers = gpuLayers;
            _settings.ManualMaxTokens = maxTokens;
        }

        return _resourceManager.CreatePlan(
            GetSelectedResourceMode(),
            snapshot,
            model,
            manualContextSize,
            manualGpuLayers,
            manualMaxTokens);
    }

    private void RecalculateResourcePlan(ModelDescriptor model)
    {
        try
        {
            ModelResourceInfo modelInfo = _ggufMetadataReader.Read(model.FilePath);
            ResourcePlan plan = CreateResourcePlan(_resourceProbe.Capture(), modelInfo);
            _currentModelResourceInfo = modelInfo;
            _currentResourcePlan = plan;
            ShowResourcePlan(plan);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            _currentResourcePlan = null;
            ResourcePlanText.Text = $"Не удалось рассчитать план ресурсов: {ex.Message}";
        }
    }

    private void ShowResourcePlan(ResourcePlan plan)
    {
        if (plan.Mode != ResourceMode.Manual)
        {
            ShowPlanValuesInControls(plan);
        }

        ResourcePlanText.Text =
            $"Режим: {plan.Mode}; контекст: {plan.ContextSize}; GPU Layers: {plan.GpuLayers}; " +
            $"ответ: {plan.MaxOutputTokens}; бюджет запроса: {plan.PromptBudgetTokens}. " +
            $"Запуск: {(plan.CanStart ? "разрешён" : "запрещён")}.\n" +
            string.Join(Environment.NewLine, plan.Warnings) +
            (_activeResourcePlan is { } activePlan
                ? $"\nАктивная сессия: {activePlan.Mode}, контекст {activePlan.ContextSize}, " +
                  $"GPU Layers {activePlan.GpuLayers}, ответ {activePlan.MaxOutputTokens}."
                : string.Empty);
    }

    private void ShowPlanValuesInControls(ResourcePlan plan)
    {
        ContextSizeTextBox.Text = plan.ContextSize.ToString(CultureInfo.InvariantCulture);
        GpuLayersTextBox.Text = plan.GpuLayers.ToString(CultureInfo.InvariantCulture);
        ManualMaxTokensTextBox.Text = plan.MaxOutputTokens.ToString(CultureInfo.InvariantCulture);
    }

    private void SaveManualSettingsFromControls()
    {
        if (int.TryParse(ContextSizeTextBox.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int contextSize)
            && contextSize > 0)
        {
            _settings.ContextSize = contextSize;
        }
        if (int.TryParse(GpuLayersTextBox.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int gpuLayers)
            && gpuLayers >= -1)
        {
            _settings.GpuLayers = gpuLayers;
        }
        if (int.TryParse(ManualMaxTokensTextBox.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int maxTokens)
            && maxTokens > 0)
        {
            _settings.ManualMaxTokens = maxTokens;
        }
    }

    private void CaptureSettingsFromControls()
    {
        var defaults = new LapSettings();
        _settings.ResourceMode = GetSelectedResourceMode().ToString();
        _settings.StopOtherServerOnStart = StopOtherServerOnStartCheckBox.IsChecked ?? true;
        _settings.AgentInternetAccessEnabled = AgentInternetAccessCheckBox.IsChecked ?? true;
        _settings.AgentExtendedToolsEnabled = AgentExtendedToolsCheckBox.IsChecked ?? true;
        _settings.AgentComputerControlEnabled = AgentComputerControlCheckBox.IsChecked ?? false;
        _settings.AgentExtraPowerShellCommands = NormalizeExtraPowerShellCommands(AgentExtraCommandsTextBox.Text);
        _settings.ModelsDirectory = NormalizeDirectoryForSave(
            DirectoryTextBox.Text.Trim(),
            defaults.ModelsDirectory);
        _settings.LlamaServerExecutablePath = NormalizeFileForSave(
            ExecutablePathTextBox.Text.Trim(),
            defaults.LlamaServerExecutablePath);

        if (ModelsList.SelectedItem is ModelDescriptor selectedModel)
        {
            _settings.SelectedModelPath = NormalizeFileForSave(
                selectedModel.FilePath,
                defaults.SelectedModelPath,
                requireGguf: true);
        }
        else
        {
            _settings.SelectedModelPath = NormalizeFileForSave(
                _settings.SelectedModelPath,
                defaults.SelectedModelPath,
                requireGguf: true);
        }

        _settings.AdditionalArguments = AdditionalArgumentsTextBox.Text ?? string.Empty;

        _settings.StableDiffusionExecutablePath = NormalizeFileForSave(
            StableDiffusionExecutablePathTextBox.Text.Trim(),
            defaults.StableDiffusionExecutablePath);
        _settings.StableDiffusionServerExecutablePath = NormalizeFileForSave(
            SdServerExecutablePathTextBox.Text.Trim(),
            defaults.StableDiffusionServerExecutablePath);
        if (int.TryParse(
                SdServerPortTextBox.Text.Trim(),
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out int sdServerPort) &&
            sdServerPort is >= 1 and <= 65535)
        {
            _settings.StableDiffusionServerPort = sdServerPort;
        }
        _settings.StableDiffusionModelPath = StableDiffusionModelTextBox.Text.Trim();
        _settings.StableDiffusionModelsDirectory = NormalizeDirectoryForSave(
            StableDiffusionModelsDirectoryTextBox.Text.Trim(),
            defaults.StableDiffusionModelsDirectory);
        _settings.ImageOutputDirectory = NormalizeOutputDirectoryForSave(
            ImageOutputDirectoryTextBox.Text,
            _settings.ImageOutputDirectory);

        _settings.AceStepExecutablePath = NormalizeFileForSave(
            AceStepExecutablePathTextBox.Text.Trim(),
            defaults.AceStepExecutablePath);
        _settings.AceStepModelsDirectory = NormalizeDirectoryForSave(
            AceStepModelsDirectoryTextBox.Text.Trim(),
            defaults.AceStepModelsDirectory);
        if (int.TryParse(
                AceStepPortTextBox.Text.Trim(),
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out int aceStepPort) &&
            aceStepPort is >= 1 and <= 65535)
        {
            _settings.AceStepPort = aceStepPort;
        }
        _settings.MusicOutputDirectory = NormalizeOutputDirectoryForSave(
            MusicOutputDirectoryTextBox.Text,
            _settings.MusicOutputDirectory);

        string host = HostTextBox.Text.Trim();
        _settings.Host = !string.IsNullOrWhiteSpace(host) &&
                         Uri.CheckHostName(host) != UriHostNameType.Unknown
            ? host
            : defaults.Host;

        if (int.TryParse(
                PortTextBox.Text,
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out int port) &&
            port is >= 1 and <= 65535)
        {
            _settings.Port = port;
        }

        if (GetSelectedResourceMode() == ResourceMode.Manual && int.TryParse(
                ContextSizeTextBox.Text,
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out int contextSize) &&
            contextSize > 0)
        {
            _settings.ContextSize = contextSize;
        }

        if (GetSelectedResourceMode() == ResourceMode.Manual && int.TryParse(
                GpuLayersTextBox.Text,
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out int gpuLayers) &&
            gpuLayers >= -1)
        {
            _settings.GpuLayers = gpuLayers;
        }

        if (GetSelectedResourceMode() == ResourceMode.Manual
            && int.TryParse(ManualMaxTokensTextBox.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int maxTokens)
            && maxTokens > 0)
        {
            _settings.ManualMaxTokens = maxTokens;
        }
    }

    private static string NormalizeDirectoryForSave(
        string path,
        string fallback)
    {
        try
        {
            return Directory.Exists(path)
                ? Path.GetFullPath(path)
                : fallback;
        }
        catch (Exception)
        {
            return fallback;
        }
    }

    private static string NormalizeFileForSave(
        string path,
        string fallback,
        bool requireGguf = false)
    {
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
        catch (Exception)
        {
            return fallback;
        }
    }
    
    private void ClearApiConnection()
    {
        _generationCancellation?.Cancel();

        _apiClient = _localApiClient;
        _agentModelClient = null;
        _agentOrchestrators.Clear();
        _serverAddress = null;
        _apiModelId = null;

        _contextManager = null;
        _contextBudget = null;
        _contextWindowTokens = null;

        ConnectApiButton.IsEnabled = false;
        SendMessageButton.IsEnabled = false;
    }
    
    private void ClearEngineSession()
    {
        ClearApiConnection();

        _contextWindowTokens = null;
        _activeResourcePlan = null;
        _resourceConfigurationLocked = false;
        if (_currentModelResourceInfo is not null)
        {
            ResourcePlanText.Text =
                "Активная сессия завершена. Текущий план: " +
                $"{_currentResourcePlan?.Mode}, контекст {_currentResourcePlan?.ContextSize}, " +
                $"GPU Layers {_currentResourcePlan?.GpuLayers}, ответ {_currentResourcePlan?.MaxOutputTokens}.";
        }

        UpdateEngineControls(_engine.State);
    }

    private void ResetActivePlanAfterConnectionFailure()
    {
        ClearApiConnection();
        _activeResourcePlan = null;
        _contextWindowTokens = null;
        _contextBudget = null;
        _contextManager = null;
        _resourceConfigurationLocked = _engine.State is EngineState.Starting or EngineState.Running or EngineState.Stopping;
        if (_engine.State == EngineState.Running)
        {
            StatusText.Text = "План активной сессии сброшен из-за ошибки подключения. Останови движок перед повторным запуском.";
        }
        UpdateEngineControls(_engine.State);
    }
    
    private void Engine_StateChanged(
        object? sender,
        EngineStateChangedEventArgs e)
    {
        // Значение фиксируем в момент события: при остановке ради генерации
        // изображения сессия не сбрасывается, а llama-server затем восстанавливается.
        bool preserveSession = Volatile.Read(ref _preserveSessionOnEngineStop);

        if (!preserveSession &&
            e.CurrentState is (EngineState.Stopping or EngineState.Stopped or EngineState.Faulted))
        {
            _apiConnectionCancellation?.Cancel();
        }

        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!IsCloudMode &&
                !preserveSession &&
                e.CurrentState == EngineState.Stopping)
            {
                ClearApiConnection();
                _contextWindowTokens = null;
                _activeResourcePlan = null;
                _resourceConfigurationLocked = true;
            }

            UpdateEngineControls(e.CurrentState);

            if (!IsCloudMode && e.CurrentState is (EngineState.Stopped or EngineState.Faulted))
            {
                if (!preserveSession)
                    ClearEngineSession();
                if (e.CurrentState == EngineState.Faulted)
                {
                    AppendLog("[LAP] Процесс llama-server завершился с ошибкой.");
                    App.Logger?.Warning("Процесс llama-server завершился с ошибкой.");
                }
                else
                {
                    AppendLog("[LAP] Процесс llama-server завершён.");
                    App.Logger?.Information("Процесс llama-server завершён.");
                }
            }

            HandleLlamaWebChatEngineStateChanged(e.CurrentState);
        }));
    }

    private void Engine_OutputReceived(
        object? sender,
        EngineOutputEventArgs e)
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            string prefix = e.IsError ? "[ERROR] " : "";

            AppendLog(prefix + e.Message);
        }));
    }

    private void AppendLog(string message)
    {
        LogTextBox.AppendText(message + Environment.NewLine);

        if (LogTextBox.Text.Length > 100000)
        {
            LogTextBox.Text = LogTextBox.Text[^80000..];
        }

        LogTextBox.ScrollToEnd();
    }

    private void UpdateEngineControls(EngineState state)
    {
        EngineStateText.Text = $"Состояние: {GetStateName(state)}";

        bool cloudSettingsAvailable =
            _generationCancellation is null &&
            !_isSavingUserMessage &&
            !_isConversationMutationInProgress &&
            !_isLoadingConversation &&
            !_isScanning &&
            !_isApplyingCloudSettings &&
            _apiConnectionTask is not { IsCompleted: false } &&
            _apiConnectionCancellation is null;
        ConnectionModeComboBox.IsEnabled = cloudSettingsAvailable &&
            state is not (EngineState.Starting or EngineState.Stopping);
        ChatModeComboBox.IsEnabled = cloudSettingsAvailable;
        CloudBaseUrlTextBox.IsEnabled = cloudSettingsAvailable;
        CloudModelIdTextBox.IsEnabled = cloudSettingsAvailable;
        CloudContextWindowTextBox.IsEnabled = cloudSettingsAvailable;
        CloudMaxOutputTextBox.IsEnabled = cloudSettingsAvailable;
        CloudApiKeyPasswordBox.IsEnabled = cloudSettingsAvailable;
        SaveCloudSettingsButton.IsEnabled = cloudSettingsAvailable;
        DeleteCloudApiKeyButton.IsEnabled = cloudSettingsAvailable && _hasSavedCloudApiKey;

        bool resourceConfigurationAvailable =
            !_resourceConfigurationLocked &&
            state is EngineState.Stopped or EngineState.Faulted;
        ScanButton.IsEnabled = resourceConfigurationAvailable && !_isScanning;
        ModelsList.IsEnabled = resourceConfigurationAvailable;
        ResourceModeComboBox.IsEnabled = resourceConfigurationAvailable;
        ContextSizeTextBox.IsEnabled = resourceConfigurationAvailable;
        GpuLayersTextBox.IsEnabled = resourceConfigurationAvailable;
        ManualMaxTokensTextBox.IsEnabled = resourceConfigurationAvailable;
        AdditionalArgumentsTextBox.IsEnabled = resourceConfigurationAvailable;

        StartEngineButton.IsEnabled =
            resourceConfigurationAvailable && !IsCloudMode;

        StopEngineButton.IsEnabled =
            !IsCloudMode && state is (EngineState.Starting or EngineState.Running);

        RestoreLocalEngineButton.IsEnabled =
            !IsCloudMode &&
            resourceConfigurationAvailable &&
            _localModelCoordinator.LastLaunchSnapshot is not null;

        ConnectApiButton.IsEnabled =
            (IsCloudMode || (state == EngineState.Running && _activeResourcePlan is { CanStart: true })) &&
            _apiModelId is null &&
            _apiConnectionCancellation is null;

        UpdateChatEngineBar(state);
        UpdateConversationActionAvailability();
        UpdateAgentDirectoryButtons();
        UpdateAgentContextUsage();
    }

    /// <summary>Строка модели в чате: состояние движка, цветная точка и кнопки запуска/остановки.</summary>
    private void UpdateChatEngineBar(EngineState state)
    {
        if (ChatEngineStatusText is null || ChatEngineDot is null ||
            ChatStartEngineButton is null || ChatStopEngineButton is null)
            return;

        bool cloud = IsCloudMode;
        string modelName = ModelsList.SelectedItem is ModelDescriptor model
            ? model.Name
            : "Модель не выбрана";

        if (cloud)
        {
            string cloudModel = string.IsNullOrWhiteSpace(_settings.CloudModelId)
                ? "облако не настроено"
                : _settings.CloudModelId.Trim();
            ChatEngineStatusText.Text = _apiModelId is not null
                ? $"Облако · {cloudModel}"
                : $"Облако · {cloudModel} · нет подключения";
            ChatEngineDot.Fill = (Brush)FindResource(_apiModelId is not null ? "SuccessBrush" : "MutedBrush");
        }
        else
        {
            string stateText = state switch
            {
                EngineState.Stopped => "остановлена",
                EngineState.Starting => "запускается…",
                EngineState.Running => _apiModelId is not null ? "готова" : "запускается API…",
                EngineState.Stopping => "останавливается…",
                EngineState.Faulted => "ошибка запуска",
                _ => "неизвестно"
            };
            ChatEngineStatusText.Text = $"{modelName} · {stateText}";
            string dotBrush = state switch
            {
                EngineState.Running when _apiModelId is not null => "SuccessBrush",
                EngineState.Running or EngineState.Starting or EngineState.Stopping => "WarningBrush",
                EngineState.Faulted => "DangerBrush",
                _ => "MutedBrush"
            };
            ChatEngineDot.Fill = (Brush)FindResource(dotBrush);
        }

        ChatEngineStatusText.ToolTip = ChatEngineStatusText.Text;
        ChatStartEngineButton.Visibility = cloud
            ? Visibility.Collapsed
            : state is EngineState.Stopped or EngineState.Faulted
                ? Visibility.Visible
                : Visibility.Collapsed;
        ChatStopEngineButton.Visibility = cloud
            ? Visibility.Collapsed
            : state is EngineState.Starting or EngineState.Running or EngineState.Stopping
                ? Visibility.Visible
                : Visibility.Collapsed;
        ChatStartEngineButton.IsEnabled = StartEngineButton.IsEnabled;
        ChatStopEngineButton.IsEnabled = StopEngineButton.IsEnabled;
    }

    private static string GetStateName(EngineState state)
    {
        return state switch
        {
            EngineState.Stopped => "остановлен",
            EngineState.Starting => "запускается",
            EngineState.Running => "процесс запущен",
            EngineState.Stopping => "останавливается",
            EngineState.Faulted => "ошибка",
            _ => "неизвестно"
        };
    }

    private async void MainWindow_Closing(
        object? sender,
        System.ComponentModel.CancelEventArgs e)
    {
        if (_allowClose)
            return;

        if (_isClosing)
        {
            e.Cancel = true;
            return;
        }

        _isClosing = true;
        e.Cancel = true;
        IsEnabled = false;

        if (_generationCancellation is not null)
        {
            _generationCancellation.Cancel();
            if (_generationTask is not null)
                await _generationTask;
        }

        if (_isSavingUserMessage)
        {
            _isClosing = false;
            IsEnabled = true;
            return;
        }

        if (_hasUnsavedConversationChanges && _selectedConversationId is not null)
        {
            if (!await PromptSaveBeforeLeavingAsync())
            {
                _isClosing = false;
                IsEnabled = true;
                return;
            }
        }

        await SaveSettingsAsync(showWarning: false);

        _windowClosingCancellation.Cancel();
        _apiConnectionCancellation?.Cancel();
        _generationCancellation?.Cancel();

        try
        {
            LocalModelOperationResult sdStopResult = await _localModelCoordinator.StopSdServerAsync();
            if (sdStopResult.Outcome == LocalModelOperationOutcome.Failed)
            {
                AppendLog(
                    $"Ошибка остановки sd-server при закрытии: {sdStopResult.ErrorMessage}");
            }
        }
        catch (Exception ex)
        {
            AppendLog($"Ошибка остановки sd-server при закрытии: {ex.Message}");
        }

        try
        {
            LocalModelOperationResult engineStopResult = await _localModelCoordinator.StopLocalEngineAsync();
            if (engineStopResult.Outcome == LocalModelOperationOutcome.Failed)
            {
                AppendLog(
                    $"Ошибка остановки при закрытии: {engineStopResult.ErrorMessage}");
            }
        }
        catch (Exception ex)
        {
            AppendLog(
                $"Ошибка остановки при закрытии: {ex.Message}");
        }

        try
        {
            await Task.WhenAll(
                _apiConnectionTask ?? Task.CompletedTask,
                _generationTask ?? Task.CompletedTask);
        }
        catch (Exception ex)
        {
            AppendLog(
                $"Ошибка завершения фоновой операции при закрытии: {ex.Message}");
        }
        finally
        {
            try
            {
                _llamaWebChatLoadVersion++;
                CancelLlamaWebChatLoading();
                _musicPlayer.Dispose();
                _imageGenerationService.Dispose();
                _musicGenerationService.Dispose();
                _sdImageSaveAdapter.Dispose();
                SdWebView.Dispose();
                LlamaWebView.Dispose();
                _localModelCoordinator.Dispose();
                _sdServerManager.Dispose();
            }
            catch (Exception ex)
            {
                AppendLog(
                    $"Ошибка освобождения WebView2 при закрытии: {ex.Message}");
            }

            _httpClient.Dispose();
            _windowClosingCancellation.Dispose();

            _allowClose = true;
            Close();
        }
    }
}
