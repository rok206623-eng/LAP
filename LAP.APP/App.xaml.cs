using LAP.Core.Configuration;
using LAP.Core.Conversations;
using LAP.Core.Images;
using LAP.Core.Logging;
using LAP.Storage;
using System.Windows;

namespace LAP.APP;

public partial class App : Application
{
    public static ConfigurationService Configuration { get; private set; } = null!;

    public static ILapLogger Logger { get; private set; } = null!;

    private IConversationRepository? _conversationRepository;
    private IImageGenerationRepository? _imageGenerationRepository;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        try
        {
            Configuration = new ConfigurationService();
            LapSettings settings = await Configuration.LoadAsync();

            Logger = new FileLapLogger();
            Logger.Information("LAP application started.");

            _conversationRepository = new SqliteConversationRepository();
            IReadOnlyList<Conversation> conversations =
                await _conversationRepository.GetConversationsAsync();
            Logger.Information($"Conversation database initialized; {conversations.Count} conversation(s) available.");

            _imageGenerationRepository = new SqliteImageGenerationRepository();
            Logger.Information("Image generation database initialized.");

            var mainWindow = new MainWindow(
                settings,
                Configuration,
                _conversationRepository,
                _imageGenerationRepository);
            mainWindow.Show();
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                $"Не удалось запустить LAP:\n{ex.Message}",
                "Ошибка запуска",
                MessageBoxButton.OK,
                MessageBoxImage.Error
            );

            Shutdown(1);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        Logger?.Information("LAP application stopped.");
        // The repository owns no long-lived SQLite handles; every operation
        // disposes its connection. Drop the application-owned reference on exit.
        _conversationRepository = null;
        _imageGenerationRepository = null;
        base.OnExit(e);
    }
}
