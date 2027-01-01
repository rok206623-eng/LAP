using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;

namespace LAP.Models.Images;

public enum StableDiffusionServerState
{
    Stopped,
    Starting,
    Running,
    Stopping,
    Faulted
}

public sealed record StableDiffusionServerStartResult(
    bool Started,
    bool WebUiAvailable,
    Uri? Address,
    string? ErrorMessage);

/// <summary>
/// Управляет процессом sd-server.exe (сервер stable-diffusion.cpp со встроенным Web UI).
/// LAP запускает сервер на 127.0.0.1, ждёт готовности HTTP и останавливает процесс при выходе.
/// </summary>
public sealed class StableDiffusionServerManager : IDisposable
{
    private static readonly TimeSpan ReadinessTimeout = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan ReadinessPollInterval = TimeSpan.FromMilliseconds(400);
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(3);
    private const int MaxRecentLines = 40;

    // Поддержка --weight-residency-ttl по пути к sd-server.exe: неизвестный флаг
    // завершает процесс при старте, поэтому наличие проверяется один раз по --help.
    private static readonly Dictionary<string, bool> WeightResidencySupport = new(StringComparer.OrdinalIgnoreCase);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly HttpClient _httpClient = new() { Timeout = Timeout.InfiniteTimeSpan };
    private readonly object _linesGate = new();
    private readonly Queue<string> _recentLines = new();

    private Process? _process;
    private CancellationTokenSource? _startCancellation;
    private bool _disposed;

    public StableDiffusionServerState State { get; private set; } = StableDiffusionServerState.Stopped;

    public Uri? BaseAddress { get; private set; }

    public bool WebUiAvailable { get; private set; }

    public string? LastError { get; private set; }

    /// <summary>Спецификация модели, с которой запущен работающий сервер (null — сервер без модели).</summary>
    public string? RunningModelSpec { get; private set; }

    /// <summary>Запущен ли сервер с освобождением весов из VRAM после задания.</summary>
    public bool ReleasesWeightsAfterJob { get; private set; }

    public event EventHandler<StableDiffusionServerState>? StateChanged;

    public event EventHandler<string>? OutputReceived;

    /// <param name="releaseWeightsAfterJob">
    /// Освобождать веса модели из VRAM сразу после задания. Задаётся, когда на том же
    /// устройстве остаётся llama-server: резидентные веса sd-server вытесняют его
    /// и следующий decode завершается vk::Device::allocateMemory ErrorOutOfDeviceMemory.
    /// </param>
    public async Task<StableDiffusionServerStartResult> StartAsync(
        string executablePath,
        string modelsDirectory,
        int port,
        string? outputDirectory = null,
        CancellationToken cancellationToken = default,
        string? modelSpec = null,
        bool releaseWeightsAfterJob = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);

        if (port is < 1 or > 65535)
            return new(false, false, null, "Некорректный порт sd-server. Укажи число от 1 до 65535.");

        if (!File.Exists(executablePath))
            return new(false, false, null, $"Файл sd-server не найден: {executablePath}");

        string fileName = Path.GetFileNameWithoutExtension(executablePath);
        if (fileName.Contains("sd-cli", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(fileName, "sd", StringComparison.OrdinalIgnoreCase))
        {
            return new(
                false,
                false,
                null,
                "Указан путь к sd-cli.exe. Для встроенного Web UI нужен sd-server.exe (отдельная сборка сервера).");
        }

        IReadOnlyList<string> modelArguments = Array.Empty<string>();
        string? startupModelSpec = null;
        if (!string.IsNullOrWhiteSpace(modelSpec))
        {
            try
            {
                modelArguments = StableDiffusionCommandLine.ParseModelArguments(modelSpec);
                startupModelSpec = modelSpec.Trim();
            }
            catch (ArgumentException ex)
            {
                return new(false, false, null, $"Некорректная модель sd-server: {ex.Message}");
            }
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        using var startCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            if (IsProcessAlive())
            {
                // Уже управляемый LAP сервер работает: второй экземпляр не запускаем.
                return new(true, WebUiAvailable, BaseAddress, null);
            }

            // Чужой процесс на этом порту LAP не использует: он не может им управлять
            // и не должен его останавливать. Сообщаем о занятом порте до запуска.
            if (await IsPortInUseAsync(port, startCancellation.Token).ConfigureAwait(false))
            {
                return Fail(
                    $"Порт {port} уже занят другим процессом. LAP не запускает и не останавливает чужой сервер; " +
                    "освободи порт или укажи другой в настройках sd-server.");
            }

            LastError = null;
            RunningModelSpec = null;
            ReleasesWeightsAfterJob = false;
            BaseAddress = new UriBuilder(Uri.UriSchemeHttp, "127.0.0.1", port).Uri;
            ResetRecentLines();
            SetState(StableDiffusionServerState.Starting);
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

            // Модель загружается так же, как в sd-cli (Studio): -m <файл> или компоненты.
            // Без неё sd-server отвечает 503 "No current model is configured" на задания API.
            if (modelArguments.Count > 0)
            {
                foreach (string argument in modelArguments)
                {
                    startInfo.ArgumentList.Add(argument);
                }
            }

            if (!string.IsNullOrWhiteSpace(modelsDirectory))
            {
                startInfo.ArgumentList.Add("--model-dir");
                startInfo.ArgumentList.Add(modelsDirectory);
            }

            // --output-dir в sd-server задаёт каталог для записей DGL и просмотра медиа.
            // Результаты обычных заданий Studio он не сохраняет (этим занимается адаптер LAP).
            if (!string.IsNullOrWhiteSpace(outputDirectory))
            {
                try
                {
                    Directory.CreateDirectory(outputDirectory);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or System.Security.SecurityException)
                {
                    // Ошибка каталога не мешает запуску сервера; её покажет адаптер сохранения.
                }

                startInfo.ArgumentList.Add("--output-dir");
                startInfo.ArgumentList.Add(outputDirectory);
            }

            startInfo.ArgumentList.Add("--listen-ip");
            startInfo.ArgumentList.Add("127.0.0.1");
            startInfo.ArgumentList.Add("--listen-port");
            startInfo.ArgumentList.Add(port.ToString(CultureInfo.InvariantCulture));

            if (releaseWeightsAfterJob && await SupportsWeightResidencyTtlAsync(executablePath).ConfigureAwait(false))
            {
                startInfo.ArgumentList.Add("--weight-residency-ttl");
                startInfo.ArgumentList.Add("0");
                ReleasesWeightsAfterJob = true;
            }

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
                    return Fail("Не удалось запустить sd-server: процесс не стартовал.");
                }
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
            {
                process.Dispose();
                return Fail($"Не удалось запустить sd-server: {ex.Message}");
            }

            _process = process;
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            DateTime deadline = DateTime.UtcNow + ReadinessTimeout;
            SdServerProbe probe = default;
            bool reachable = false;

            while (DateTime.UtcNow < deadline)
            {
                startCancellation.Token.ThrowIfCancellationRequested();

                if (process.HasExited)
                {
                    int exitCode = process.ExitCode;
                    string detail = GetRecentLines();
                    string message = $"sd-server завершился с кодом {exitCode} до готовности HTTP.";
                    if (detail.Length > 0)
                        message += " " + detail;
                    return Fail(message);
                }

                probe = await ProbeAsync(BaseAddress, startCancellation.Token).ConfigureAwait(false);
                if (probe.Reachable)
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
                    $"sd-server не ответил по адресу {BaseAddress} за {ReadinessTimeout.TotalSeconds:F0} с. " +
                    "Проверь журнал sd-server и порт.");
            }

            // Отвечает чужой процесс, а наш уже завершился: сервер не наш, Running не ставим.
            if (process.HasExited)
            {
                int exitCode = process.ExitCode;
                string detail = GetRecentLines();
                string message = $"sd-server завершился с кодом {exitCode} до готовности HTTP.";
                if (detail.Length > 0)
                    message += " " + detail;
                return Fail(message);
            }

            WebUiAvailable = probe.HasWebUi;
            RunningModelSpec = startupModelSpec;
            LastError = null;
            SetState(StableDiffusionServerState.Running);
            return new(true, WebUiAvailable, BaseAddress, null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            StopProcessAfterFailedStart();
            throw;
        }
        catch (OperationCanceledException)
        {
            StopProcessAfterFailedStart();
            return new(false, false, BaseAddress, "Запуск sd-server отменён.");
        }
        finally
        {
            if (ReferenceEquals(_startCancellation, startCancellation))
                _startCancellation = null;
            _gate.Release();
        }
    }

    public async Task StopAsync()
    {
        _startCancellation?.Cancel();

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            Process? process = _process;
            _process = null;

            if (process is null)
            {
                RunningModelSpec = null;
                ReleasesWeightsAfterJob = false;
                if (State != StableDiffusionServerState.Stopped)
                {
                    WebUiAvailable = false;
                    BaseAddress = null;
                    SetState(StableDiffusionServerState.Stopped);
                }
                return;
            }

            if (State != StableDiffusionServerState.Stopped)
                SetState(StableDiffusionServerState.Stopping);

            process.Exited -= OnProcessExited;
            KillProcess(process);

            try
            {
                using var waitCancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await process.WaitForExitAsync(waitCancellation.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Процесс не завершился за отведённое время; Kill уже отправлен.
            }
            catch (InvalidOperationException)
            {
                // Процесс уже завершён.
            }
            finally
            {
                process.Dispose();
            }

            WebUiAvailable = false;
            BaseAddress = null;
            RunningModelSpec = null;
            ReleasesWeightsAfterJob = false;
            SetState(StableDiffusionServerState.Stopped);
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
        try
        {
            _startCancellation?.Cancel();
            Process? process = _process;
            _process = null;
            if (process is not null)
            {
                process.Exited -= OnProcessExited;
                KillProcess(process);
                process.Dispose();
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            // Процесс уже недоступен.
        }

        _gate.Dispose();
        _httpClient.Dispose();
    }

    private static async Task<bool> IsPortInUseAsync(int port, CancellationToken cancellationToken)
    {
        try
        {
            using var client = new TcpClient();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(1));
            await client.ConnectAsync(IPAddress.Loopback, port, timeout.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (SocketException)
        {
            return false;
        }
        catch (IOException)
        {
            return false;
        }
    }

    private static async Task<bool> SupportsWeightResidencyTtlAsync(string executablePath)
    {
        lock (WeightResidencySupport)
        {
            if (WeightResidencySupport.TryGetValue(executablePath, out bool cached))
                return cached;
        }

        bool supported = false;
        try
        {
            var probeInfo = new ProcessStartInfo
            {
                FileName = executablePath,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(executablePath) ?? string.Empty
            };
            probeInfo.ArgumentList.Add("--help");

            using Process? probe = Process.Start(probeInfo);
            if (probe is not null)
            {
                Task<string> output = probe.StandardOutput.ReadToEndAsync();
                _ = probe.StandardError.ReadToEndAsync();

                using var probeTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                try
                {
                    await probe.WaitForExitAsync(probeTimeout.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    probe.Kill(entireProcessTree: true);
                }

                if (probe.HasExited)
                {
                    string help = await output.ConfigureAwait(false);
                    supported = help.Contains("--weight-residency-ttl", StringComparison.Ordinal);
                }
            }
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException or NotSupportedException)
        {
            // Проверка не удалась: флаг не добавляем, sd-server работает как раньше.
            supported = false;
        }

        lock (WeightResidencySupport)
        {
            WeightResidencySupport[executablePath] = supported;
        }

        return supported;
    }

    private StableDiffusionServerStartResult Fail(string message)
    {
        RunningModelSpec = null;
        ReleasesWeightsAfterJob = false;
        LastError = message;
        SetState(StableDiffusionServerState.Faulted);
        return new(false, false, BaseAddress, message);
    }

    private void StopProcessAfterFailedStart()
    {
        Process? process = _process;
        _process = null;
        if (process is not null)
        {
            process.Exited -= OnProcessExited;
            KillProcess(process);
            process.Dispose();
        }

        WebUiAvailable = false;
        BaseAddress = null;
        RunningModelSpec = null;
        ReleasesWeightsAfterJob = false;
        if (State != StableDiffusionServerState.Stopped)
            SetState(StableDiffusionServerState.Stopped);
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

        // Событие может прийти после штатной остановки; обрабатываем только неожиданный выход.
        if (!ReferenceEquals(_process, process) || State != StableDiffusionServerState.Running)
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
        string message = $"sd-server завершился с кодом {exitCode}.";
        if (detail.Length > 0)
            message += " " + detail;

        LastError = message;
        WebUiAvailable = false;
        BaseAddress = null;
        RunningModelSpec = null;
        SetState(StableDiffusionServerState.Faulted);
    }

    private void KillProcess(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            // Процесс уже завершился.
        }
    }

    private void SetState(StableDiffusionServerState state)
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

    private readonly record struct SdServerProbe(bool Reachable, bool HasWebUi);

    private async Task<SdServerProbe> ProbeAsync(Uri baseAddress, CancellationToken cancellationToken)
    {
        // Готовность API: GET /v1/models отвечает 200. Сервер открывает порт только после
        // проверки модели, заданной аргументами запуска; одного факта запуска процесса мало.
        using (var apiTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            apiTimeout.CancelAfter(ProbeTimeout);
            try
            {
                using var apiRequest = new HttpRequestMessage(
                    HttpMethod.Get,
                    new Uri(baseAddress, "/v1/models"));
                using HttpResponseMessage apiResponse = await _httpClient.SendAsync(
                    apiRequest,
                    HttpCompletionOption.ResponseHeadersRead,
                    apiTimeout.Token).ConfigureAwait(false);

                if (!apiResponse.IsSuccessStatusCode)
                    return default;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return default;
            }
            catch (HttpRequestException)
            {
                return default;
            }
            catch (IOException)
            {
                return default;
            }
            catch (ObjectDisposedException)
            {
                return default;
            }
        }

        bool hasWebUi = false;
        using (var webTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            webTimeout.CancelAfter(ProbeTimeout);
            try
            {
                using var webRequest = new HttpRequestMessage(HttpMethod.Get, baseAddress);
                webRequest.Headers.Accept.ParseAdd("text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");

                using HttpResponseMessage webResponse = await _httpClient.SendAsync(
                    webRequest,
                    HttpCompletionOption.ResponseHeadersRead,
                    webTimeout.Token).ConfigureAwait(false);

                if (webResponse.IsSuccessStatusCode &&
                    webResponse.Content.Headers.ContentType?.MediaType is { } mediaType &&
                    mediaType.Contains("html", StringComparison.OrdinalIgnoreCase))
                {
                    string body = await webResponse.Content
                        .ReadAsStringAsync(webTimeout.Token)
                        .ConfigureAwait(false);
                    hasWebUi =
                        (body.Contains("<html", StringComparison.OrdinalIgnoreCase) ||
                         body.Contains("<!doctype html", StringComparison.OrdinalIgnoreCase)) &&
                        body.Trim().Length > 0;
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // Тайм-аут проверки Web UI не отменяет готовность API.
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
        }

        return new SdServerProbe(true, hasWebUi);
    }
}
