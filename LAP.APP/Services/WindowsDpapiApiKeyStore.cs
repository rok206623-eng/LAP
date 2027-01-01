using System.Security.Cryptography;
using System.Text;
using System.IO;

namespace LAP.APP.Services;

/// <summary>Stores an API key encrypted for the current Windows user.</summary>
public sealed class WindowsDpapiApiKeyStore
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("LAP.CloudApiKey.v1");
    private readonly string _filePath;

    public WindowsDpapiApiKeyStore(string? filePath = null)
    {
        _filePath = filePath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "LAP",
            "cloud-api-key.dat");
    }

    public async Task SaveAsync(string apiKey, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(apiKey);
        cancellationToken.ThrowIfCancellationRequested();

        byte[] plainBytes = Encoding.UTF8.GetBytes(apiKey);
        byte[] encrypted;
        try
        {
            encrypted = ProtectedData.Protect(plainBytes, Entropy, DataProtectionScope.CurrentUser);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plainBytes);
        }

        string? directory = Path.GetDirectoryName(_filePath);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        string temporaryPath = _filePath + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(temporaryPath, encrypted, cancellationToken).ConfigureAwait(false);
            File.Move(temporaryPath, _filePath, overwrite: true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(encrypted);
            if (File.Exists(temporaryPath))
                File.Delete(temporaryPath);
        }
    }

    public async Task<string?> LoadAsync(CancellationToken cancellationToken = default)
    {
        if (!File.Exists(_filePath))
            return null;

        byte[] encrypted;
        try
        {
            encrypted = await File.ReadAllBytesAsync(_filePath, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException("Не удалось прочитать сохранённый API key.");
        }

        byte[]? plainBytes = null;
        try
        {
            plainBytes = ProtectedData.Unprotect(encrypted, Entropy, DataProtectionScope.CurrentUser);
            string key = Encoding.UTF8.GetString(plainBytes);
            if (string.IsNullOrWhiteSpace(key))
                throw new InvalidOperationException("Сохранённый API key пуст или повреждён.");
            return key;
        }
        catch (CryptographicException)
        {
            throw new InvalidOperationException("Не удалось расшифровать сохранённый API key для текущего пользователя.");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(encrypted);
            if (plainBytes is not null)
                CryptographicOperations.ZeroMemory(plainBytes);
        }
    }

    public Task DeleteAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            if (File.Exists(_filePath))
                File.Delete(_filePath);
            return Task.CompletedTask;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException("Не удалось удалить сохранённый API key.");
        }
    }
}
