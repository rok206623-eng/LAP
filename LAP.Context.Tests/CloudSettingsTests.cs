using LAP.Core.Configuration;

namespace LAP.Context.Tests;

[TestClass]
public class CloudSettingsTests
{
    [TestMethod]
    public async Task LoadAsync_OldSettings_UsesCloudDefaults()
    {
        string path = CreateTemporaryPath();
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, """
                { "Host": "127.0.0.1", "Port": 9000, "ContextSize": 4096 }
                """);
            var service = new ConfigurationService(path);

            LapSettings settings = await service.LoadAsync();

            Assert.AreEqual("Local", settings.ConnectionMode);
            Assert.AreEqual(string.Empty, settings.CloudBaseUrl);
            Assert.AreEqual(string.Empty, settings.CloudModelId);
            Assert.AreEqual(8192, settings.CloudContextWindowTokens);
            Assert.AreEqual(2048, settings.CloudMaxOutputTokens);
            Assert.AreEqual(128, settings.CloudSafetyMarginTokens);
            Assert.AreEqual(9000, settings.Port);
        }
        finally
        {
            DeleteSettingsFiles(path);
        }
    }

    [TestMethod]
    public async Task LoadAsync_InvalidCloudFields_FallsBackWithoutDiscardingOtherSettings()
    {
        string path = CreateTemporaryPath();
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, """
                {
                  "Host": "localhost",
                  "Port": 7777,
                  "ConnectionMode": "remote",
                  "CloudBaseUrl": "file:///not-http",
                  "CloudModelId": 42,
                  "CloudContextWindowTokens": -4,
                  "CloudMaxOutputTokens": 999999,
                  "CloudSafetyMarginTokens": -1
                }
                """);
            var service = new ConfigurationService(path);

            LapSettings settings = await service.LoadAsync();

            Assert.AreEqual("localhost", settings.Host);
            Assert.AreEqual(7777, settings.Port);
            Assert.AreEqual("Local", settings.ConnectionMode);
            Assert.AreEqual(string.Empty, settings.CloudBaseUrl);
            Assert.AreEqual(string.Empty, settings.CloudModelId);
            Assert.AreEqual(8192, settings.CloudContextWindowTokens);
            Assert.AreEqual(2048, settings.CloudMaxOutputTokens);
            Assert.AreEqual(128, settings.CloudSafetyMarginTokens);
        }
        finally
        {
            DeleteSettingsFiles(path);
        }
    }

    [TestMethod]
    public async Task SaveAsync_DoesNotSerializeApiKeyProperty()
    {
        string path = CreateTemporaryPath();
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await new ConfigurationService(path).SaveAsync(new LapSettings
            {
                CloudBaseUrl = "https://example.test/proxy/v1",
                CloudModelId = "model-a"
            });

            string json = await File.ReadAllTextAsync(path);

            Assert.IsFalse(json.Contains("ApiKey", StringComparison.OrdinalIgnoreCase));
            Assert.IsFalse(json.Contains("secret", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            DeleteSettingsFiles(path);
        }
    }

    [TestMethod]
    public async Task LlamaWebUiUrl_RoundTripsAndInvalidValueFallsBackToAuto()
    {
        string path = CreateTemporaryPath();
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await new ConfigurationService(path).SaveAsync(new LapSettings
            {
                LlamaWebUiUrl = "http://127.0.0.1:8080/custom-ui"
            });

            LapSettings loaded = await new ConfigurationService(path).LoadAsync();
            Assert.AreEqual("http://127.0.0.1:8080/custom-ui", loaded.LlamaWebUiUrl);

            await File.WriteAllTextAsync(path, """
                { "Host": "127.0.0.1", "Port": 9000, "LlamaWebUiUrl": "file:///not-http" }
                """);
            LapSettings fallback = await new ConfigurationService(path).LoadAsync();
            Assert.AreEqual(string.Empty, fallback.LlamaWebUiUrl);
            Assert.AreEqual(9000, fallback.Port);
        }
        finally
        {
            DeleteSettingsFiles(path);
        }
    }

    [TestMethod]
    public async Task OutputDirectories_NewFolderPath_IsKeptAfterReload()
    {
        string path = CreateTemporaryPath();
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string musicDirectory = Path.Combine(Path.GetDirectoryName(path)!, "Будущая музыка");
            string imageDirectory = Path.Combine(Path.GetDirectoryName(path)!, "Будущие изображения");
            await new ConfigurationService(path).SaveAsync(new LapSettings
            {
                MusicOutputDirectory = musicDirectory,
                ImageOutputDirectory = imageDirectory
            });

            LapSettings loaded = await new ConfigurationService(path).LoadAsync();

            Assert.AreEqual(Path.GetFullPath(musicDirectory), loaded.MusicOutputDirectory);
            Assert.AreEqual(Path.GetFullPath(imageDirectory), loaded.ImageOutputDirectory);
        }
        finally
        {
            DeleteSettingsFiles(path);
        }
    }

    private static string CreateTemporaryPath() => Path.Combine(
        Path.GetTempPath(), "LAP-tests", Guid.NewGuid().ToString("N"), "settings.json");

    private static void DeleteSettingsFiles(string path)
    {
        string? directory = Path.GetDirectoryName(path);
        if (directory is not null && Directory.Exists(directory))
            Directory.Delete(directory, recursive: true);
    }
}
