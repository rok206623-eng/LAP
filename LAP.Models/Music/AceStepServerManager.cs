using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text.Json;

namespace LAP.Models.Music;

public enum AceStepServerState
{
    Stopped,
    Starting,
    Running,
    Failed
}

/// <summary>Результат запуска ace-server: успех, используется чужой сервер, адрес.</summary>
public sealed record AceStepServerStartResult(
    bool Success,
    bool External,
    Uri? BaseAddress,
    string? ErrorMessage);

/// <summary>Ответ GET /props.</summary>
public sealed record AceStepPropertiesResult(
    bool Success,
    AceStepProperties? Properties,
    string? ErrorMessage);

/// <summary>
/// Компактный менеджер процесса ace-server.exe (acestep.cpp): запуск с --models,
/// готовность по GET /health, модели по GET /props.
/// Сервер на том же порту, запущенный пользователем, не останавливается:
/// LAP использует его, но не управляет его процессом.
/// </summary>
public sealed class AceStepServerManager : IDisposable
{
    private static readonly TimeSpan ReadinessTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ReadinessPollInterval = TimeSpan.FromMilliseconds(400);
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(3);
    private const int MaxRecentLines = 40;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly HttpClient _httpClient = new() { Timeout = Timeout.InfiniteTimeSpan };
    private readonly object _linesGate = new();
    private readonly Queue<string> _recentLines = new();

    private Process? _process;
    private CancellationTokenSource? _startCancellation;
    private bool _disposed;

    public AceStepServerState State { get; private set; } = AceStepServerState.Stopped;

    public Uri? BaseAddress { get; private set; }

    /// <summary>Сервер найден уже работающим: процесс запущен не LAP.</summary>
    public bool IsExternalServer { get; private set; }

    public string? LastError { get; private set; }

    public event EventHandler<AceStepServerState>? StateChanged;

    public event EventHandler<string>? OutputReceived;

    /// <summary>
    /// Запускает ace-server или подключается к работающему серверу на том же порту.
    /// </summary>
    public async Task<AceStepServerStartResult> StartAsync(
        string executablePath,
        string modelsDirectory,
        int port,
        CancellationToken cancellationToken = default)
    {
        if (port is < 1 or > 65535)
            return Fail($"Некорректный порт ace-server. Укажи число от 1 до 65535.");

        if (string.IsNullOrWhiteSpace(executablePath))
            return Fail("Не указан путь к ace-server.exe. Укажи его в настройках ACE-Step.");

        if (!File.Exists(executablePath))
            return Fail($"Файл ace-server не найден: {executablePath}");

        if (string.IsNullOrWhiteSpace(modelsDirectory))
            return Fail("Не указан каталог GGUF-моделей ACE-Step (--models).");

        if (!Directory.Exists(modelsDirectory))
            return Fail($"Каталог моделей ACE-Step не найден: {modelsDirectory}");

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        using var startCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            Uri address = new UriBuilder(Uri.UriSchemeHttp, "127.0.0.1", port).Uri;

            if (IsProcessAlive() && State == AceStepServerState.Running && BaseAddress is not null)
                return new(true, IsExternalServer, BaseAddress, null);

            // Сервер мог быть запущен пользователем раньше: готовый /health используем,
            // но процессом не владеем и при остановке не трогаем.
            if (await ProbeHealthAsync(address, startCancellation.Token).ConfigureAwait(false))
            {
                BaseAddress = address;
                IsExternalServer = true;
                LastError = null;
                SetState(AceStepServerState.Running);
                return new(true, true, address, null);
            }

            LastError = null;
            IsExternalServer = false;
            BaseAddress = address;
            ResetRecentLines();
            SetState(AceStepServerState.Starting);
            _startCancellation = startCancellation;

            var startInfo = new ProcessStartInfo
            {
                FileName = executablePath,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(executablePath) ?? string.Empty
            };

            startInfo.ArgumentList.Add("--models");
            startInfo.ArgumentList.Add(modelsDirectory);
            startInfo.ArgumentList.Add("--host");
            startInfo.ArgumentList.Add("127.0.0.1");
            startInfo.ArgumentList.Add("--port");
            startInfo.ArgumentList.Add(port.ToString(CultureInfo.InvariantCulture));

            var process = new Process
            {
                StartInfo = startInfo,
                EnableRaisingEvents = true
            };

            DataReceivedEventHandler onData = (_, e) =>
            {
                if (string.IsNullOrWhiteSpace(e.Data))
                    return;

                string line = e.Data.Trim();
                RememberLine(line);
                OutputReceived?.Invoke(this, line);
            };
            process.OutputDataReceived += onData;
            process.ErrorDataReceived += onData;
            process.Exited += OnProcessExited;

            try
            {
                if (!process.Start())
                {
                    process.Dispose();
                    return Fail("Не удалось запустить ace-server: процесс не стартовал.");
                }
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
            {
                process.Dispose();
                return Fail($"Не удалось запустить ace-server: {ex.Message}");
            }

            _process = process;
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            DateTime deadline = DateTime.UtcNow + ReadinessTimeout;
            bool reachable = false;
            while (DateTime.UtcNow < deadline)
            {
                startCancellation.Token.ThrowIfCancellationRequested();

                if (process.HasExited)
                {
                    int exitCode = process.ExitCode;
                    string detail = GetRecentLines();
                    string message = $"ace-server завершился с кодом {exitCode} до готовности HTTP.";
                    if (detail.Length > 0)
                        message += " " + detail;
                    return Fail(message);
                }

                if (await ProbeHealthAsync(address, startCancellation.Token).ConfigureAwait(false))
                {
                    reachable = true;
                    break;
                }

                await Task.Delay(ReadinessPollInterval, startCancellation.Token).ConfigureAwait(false);
            }

            if (!reachable)
            {
                KillProcess(process);
                return Fail(
                    $"ace-server не ответил по адресу {address} за {ReadinessTimeout.TotalSeconds:F0} с. " +
                    "Проверь журнал ace-server и порт в настройках.");
            }

            // Отвечает чужой процесс, а наш уже завершился: сервер не наш.
            if (process.HasExited)
            {
                int exitCode = process.ExitCode;
                string detail = GetRecentLines();
                string message = $"ace-server завершился с кодом {exitCode} до готовности HTTP.";
                if (detail.Length > 0)
                    message += " " + detail;
                return Fail(message);
            }

            LastError = null;
            SetState(AceStepServerState.Running);
            return new(true, false, address, null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            StopOwnedProcessAfterFailedStart();
            throw;
        }
        catch (OperationCanceledException)
        {
            StopOwnedProcessAfterFailedStart();
            return new(false, false, BaseAddress, "Запуск ace-server отменён.");
        }
        finally
        {
            if (ReferenceEquals(_startCancellation, startCancellation))
                _startCancellation = null;
            _gate.Release();
        }
    }

    /// <summary>Модели каталога --models из GET /props.</summary>
    public async Task<AceStepPropertiesResult> GetPropertiesAsync(
        CancellationToken cancellationToken = default)
    {
        Uri? address = BaseAddress;
        if (address is null)
            return new(false, null, "ace-server не запущен.");

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));

            using HttpResponseMessage response = await _httpClient
                .GetAsync(new Uri(address, "/props"), timeout.Token)
                .ConfigureAwait(false);
            string body = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                return new(false, null,
                    $"ace-server не вернул список моделей (HTTP {(int)response.StatusCode}): {DescribeErrorBody(body)}");
            }

            AceStepProperties? properties = AceStepProperties.TryParse(body);
            if (properties is null)
                return new(false, null, "ace-server вернул /props в неизвестном формате.");

            return new(true, properties, null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return new(false, null, "ace-server не ответил на /props за 5 с.");
        }
        catch (HttpRequestException ex)
        {
            return new(false, null, $"ace-server недоступен: {ex.Message}");
        }
        catch (IOException ex)
        {
            return new(false, null, $"Ошибка запроса /props: {ex.Message}");
        }
        catch (ObjectDisposedException)
        {
            return new(false, null, "Соединение с ace-server уже закрыто.");
        }
    }

    /// <summary>Останавливает только собственный процесс; чужой сервер остаётся работать.</summary>
    public async Task StopAsync()
    {
        _startCancellation?.Cancel();

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            Process? process = _process;
            _process = null;
            BaseAddress = null;
            IsExternalServer = false;

            if (process is null)
            {
                if (State != AceStepServerState.Stopped)
                    SetState(AceStepServerState.Stopped);
                return;
            }

            process.Exited -= OnProcessExited;
            KillProcess(process);
            process.Dispose();

            if (State != AceStepServerState.Stopped)
                SetState(AceStepServerState.Stopped);
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        StopOwnedProcessAfterFailedStart();
        _httpClient.Dispose();
        _gate.Dispose();
    }

    private async Task<bool> ProbeHealthAsync(Uri baseAddress, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(ProbeTimeout);
        try
        {
            using HttpResponseMessage response = await _httpClient
                .GetAsync(new Uri(baseAddress, "/health"), timeout.Token)
                .ConfigureAwait(false);

            return response.IsSuccessStatusCode;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (HttpRequestException)
        {
            return false;
        }
        catch (IOException)
        {
            return false;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }

    private AceStepServerStartResult Fail(string message)
    {
        LastError = message;
        SetState(AceStepServerState.Failed);
        return new(false, false, BaseAddress, message);
    }

    private void StopOwnedProcessAfterFailedStart()
    {
        Process? process = _process;
        _process = null;
        if (process is not null)
        {
            process.Exited -= OnProcessExited;
            KillProcess(process);
            process.Dispose();
        }

        BaseAddress = null;
        IsExternalServer = false;
        if (State != AceStepServerState.Stopped)
            SetState(AceStepServerState.Stopped);
    }

    private bool IsProcessAlive()
    {
        Process? process = _process;
        if (process is null)
            return false;

        try
        {
            return !process.HasExited;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private void OnProcessExited(object? sender, EventArgs e)
    {
        if (sender is not Process process)
            return;

        if (!ReferenceEquals(_process, process) || State != AceStepServerState.Running)
            return;

        int exitCode;
        try
        {
            exitCode = process.ExitCode;
        }
        catch (InvalidOperationException)
        {
            exitCode = -1;
        }

        string detail = GetRecentLines();
        string message = $"ace-server завершился с кодом {exitCode}.";
        if (detail.Length > 0)
            message += " " + detail;

        LastError = message;
        BaseAddress = null;
        IsExternalServer = false;
        SetState(AceStepServerState.Failed);
    }

    private void KillProcess(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(5_000);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            // Процесс уже завершился.
        }
    }

    private void SetState(AceStepServerState state)
    {
        State = state;
        StateChanged?.Invoke(this, state);
    }

    private void RememberLine(string line)
    {
        lock (_linesGate)
        {
            _recentLines.Enqueue(line.Length > 300 ? line[..300] + "…" : line);
            while (_recentLines.Count > MaxRecentLines)
                _recentLines.Dequeue();
        }
    }

    private void ResetRecentLines()
    {
        lock (_linesGate)
        {
            _recentLines.Clear();
        }
    }

    private string GetRecentLines()
    {
        string[] snapshot;
        lock (_linesGate)
        {
            snapshot = _recentLines.ToArray();
        }

        var meaningful = new List<string>();
        for (int index = snapshot.Length - 1; index >= 0 && meaningful.Count < 2; index--)
        {
            string line = snapshot[index].Trim();
            if (line.Length == 0)
                continue;

            meaningful.Insert(0, line);
        }

        return string.Join(" | ", meaningful);
    }

    private static string DescribeErrorBody(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
            return "пустой ответ сервера.";

        try
        {
            using JsonDocument document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("error", out JsonElement error) &&
                error.ValueKind == JsonValueKind.String &&
                error.GetString() is { Length: > 0 } message)
            {
                return message;
            }
        }
        catch (JsonException)
        {
        }

        return body.Length > 500 ? body[..500] + "…" : body;
    }
}
