using System.IO;
using LAP.Models.Engines.Common;
using LAP.Models.Images;

namespace LAP.APP.Services;

public sealed record LocalEngineLaunchRequest(
    string? ExecutablePath,
    string? ModelPath,
    string? Host,
    string? PortText,
    string? AdditionalArgumentsText);

public enum LocalEngineStartOutcome
{
    Started,
    NotReady,
    AlreadyRunning,
    CloudMode,
    InvalidRequest,
    PlanFailed,
    Failed
}

public sealed record LocalEngineStartResult(
    LocalEngineStartOutcome Outcome,
    string? ErrorMessage = null,
    string? ErrorTitle = null,
    bool IsError = false);

public enum LocalEngineStopOutcome
{
    Stopped,
    CloudMode,
    Failed
}

public sealed record LocalEngineStopResult(
    LocalEngineStopOutcome Outcome,
    string? ErrorMessage = null);

public sealed record LocalEngineLaunchSnapshot(
    LocalEngineLaunchRequest Request,
    DateTimeOffset StartedAtUtc);

public enum LocalModelOperationOutcome
{
    Succeeded,
    AlreadyRunning,
    CloudMode,
    Failed
}

public sealed record LocalModelOperationResult(
    LocalModelOperationOutcome Outcome,
    string? ErrorMessage = null,
    LocalEngineStartResult? EngineResult = null,
    StableDiffusionServerStartResult? SdServerResult = null)
{
    public bool Succeeded =>
        Outcome is LocalModelOperationOutcome.Succeeded or LocalModelOperationOutcome.AlreadyRunning;
}

/// <summary>Параметры запуска sd-server для операции с изображениями.</summary>
public sealed record SdServerLaunchParameters(
    string ExecutablePath,
    string ModelsDirectory,
    int Port,
    string? OutputDirectory = null,
    string ModelSpec = "");

public enum SdServerOperationOutcome
{
    Succeeded,
    Failed,
    Cancelled
}

/// <summary>Результат операции, выполненной при участии sd-server.</summary>
public sealed record SdServerOperationResult<T>(
    SdServerOperationOutcome Outcome,
    T? Value,
    string? ErrorMessage = null)
{
    public bool Succeeded => Outcome == SdServerOperationOutcome.Succeeded;
}

/// <summary>
/// Единая точка управления llama-server и sd-server.
/// Операции выполняются по одной. Если <see cref="StopOtherServerOnStart"/> включён,
/// перед запуском одного сервера другой останавливается, и его остановка проверяется
/// по состоянию. Если выключен, серверы могут работать одновременно.
/// </summary>
public sealed class LocalModelCoordinator : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Func<LocalEngineLaunchRequest, Task<LocalEngineStartResult>> _startLocalEngine;
    private readonly Func<Task<LocalEngineStopResult>> _stopLocalEngine;
    private readonly Func<Task<LocalEngineStopResult>>? _stopLocalEngineForImageOperation;
    private readonly Func<EngineState> _getLocalEngineState;
    private readonly StableDiffusionServerManager _sdServerManager;
    private LocalEngineLaunchSnapshot? _lastLaunchSnapshot;
    private volatile bool _stopOtherServerOnStart = true;

    public LocalModelCoordinator(
        Func<LocalEngineLaunchRequest, Task<LocalEngineStartResult>> startLocalEngine,
        Func<Task<LocalEngineStopResult>> stopLocalEngine,
        Func<EngineState> getLocalEngineState,
        StableDiffusionServerManager sdServerManager,
        Func<Task<LocalEngineStopResult>>? stopLocalEngineForImageOperation = null)
    {
        _startLocalEngine = startLocalEngine ?? throw new ArgumentNullException(nameof(startLocalEngine));
        _stopLocalEngine = stopLocalEngine ?? throw new ArgumentNullException(nameof(stopLocalEngine));
        _stopLocalEngineForImageOperation = stopLocalEngineForImageOperation;
        _getLocalEngineState = getLocalEngineState ?? throw new ArgumentNullException(nameof(getLocalEngineState));
        _sdServerManager = sdServerManager ?? throw new ArgumentNullException(nameof(sdServerManager));
    }

    /// <summary>
    /// Снимок последнего успешного запуска текстовой модели.
    /// Сохраняется и после остановки, чтобы модель можно было восстановить.
    /// </summary>
    public LocalEngineLaunchSnapshot? LastLaunchSnapshot =>
        Volatile.Read(ref _lastLaunchSnapshot);

    /// <summary>
    /// Останавливать другой сервер при запуске. По умолчанию true — серверы работают
    /// по очереди. Если false, запуск одного сервера не останавливает другой.
    /// </summary>
    public bool StopOtherServerOnStart
    {
        get => _stopOtherServerOnStart;
        set => _stopOtherServerOnStart = value;
    }

    /// <summary>
    /// LAP управляет работающим sd-server. Чужой сервер на том же порту
    /// в это состояние не попадает.
    /// </summary>
    public bool HasRunningSdServer =>
        _sdServerManager.State == StableDiffusionServerState.Running &&
        _sdServerManager.BaseAddress is not null;

    public async Task<LocalModelOperationResult> StartLocalEngineAsync(
        LocalEngineLaunchRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (HasActiveLocalEngineState())
            {
                LocalEngineStartResult runningResult;
                try
                {
                    // Ядро вернёт AlreadyRunning и выставит статус; sd-server не трогаем.
                    runningResult = await _startLocalEngine(request);
                }
                catch (Exception ex)
                {
                    return new(
                        LocalModelOperationOutcome.Failed,
                        $"Не удалось запустить llama-server: {ex.Message}");
                }

                return MapEngineStartResult(runningResult, request, updateSnapshot: false);
            }

            if (StopOtherServerOnStart)
            {
                LocalModelOperationResult? stopSdFailure = await StopSdServerForSwitchAsync();
                if (stopSdFailure is not null)
                    return stopSdFailure;
            }

            LocalEngineStartResult result;
            try
            {
                result = await _startLocalEngine(request);
            }
            catch (Exception ex)
            {
                return new(
                    LocalModelOperationOutcome.Failed,
                    $"Не удалось запустить llama-server: {ex.Message}");
            }

            return MapEngineStartResult(result, request, updateSnapshot: true);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new(LocalModelOperationOutcome.Failed, "Запуск llama-server отменён.");
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Восстанавливает текстовую модель по последнему успешному снимку запуска.
    /// Снимок сохраняется, даже если восстановление не удалось.
    /// </summary>
    public async Task<LocalModelOperationResult> RestoreLocalEngineAsync(
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            LocalEngineLaunchSnapshot? snapshot = LastLaunchSnapshot;
            if (snapshot is null)
                return new(
                    LocalModelOperationOutcome.Failed,
                    "Нет сохранённого снимка успешного запуска текстовой модели.");

            if (HasActiveLocalEngineState())
            {
                LocalEngineStartResult runningResult;
                try
                {
                    runningResult = await _startLocalEngine(snapshot.Request);
                }
                catch (Exception ex)
                {
                    return new(
                        LocalModelOperationOutcome.Failed,
                        $"Не удалось восстановить llama-server: {ex.Message}");
                }

                if (runningResult.Outcome == LocalEngineStartOutcome.AlreadyRunning)
                    return new(LocalModelOperationOutcome.AlreadyRunning, EngineResult: runningResult);
                if (runningResult.Outcome == LocalEngineStartOutcome.Started)
                    return new(LocalModelOperationOutcome.Succeeded, EngineResult: runningResult);

                return new(
                    LocalModelOperationOutcome.Failed,
                    runningResult.ErrorMessage ??
                        "Не удалось восстановить llama-server: движок не подтвердил готовность.",
                    EngineResult: runningResult);
            }

            if (StopOtherServerOnStart)
            {
                LocalModelOperationResult? stopSdFailure = await StopSdServerForSwitchAsync();
                if (stopSdFailure is not null)
                    return stopSdFailure;
            }

            LocalEngineStartResult result;
            try
            {
                result = await _startLocalEngine(snapshot.Request);
            }
            catch (Exception ex)
            {
                return new(
                    LocalModelOperationOutcome.Failed,
                    $"Не удалось восстановить llama-server: {ex.Message}");
            }

            if (result.Outcome == LocalEngineStartOutcome.Started)
                return new(LocalModelOperationOutcome.Succeeded, EngineResult: result);
            if (result.Outcome == LocalEngineStartOutcome.AlreadyRunning)
                return new(LocalModelOperationOutcome.AlreadyRunning, EngineResult: result);

            return new(
                LocalModelOperationOutcome.Failed,
                result.ErrorMessage ?? "Не удалось восстановить llama-server: движок не подтвердил готовность.",
                EngineResult: result);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new(LocalModelOperationOutcome.Failed, "Восстановление llama-server отменено.");
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<LocalModelOperationResult> StopLocalEngineAsync(
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            LocalEngineStopResult result;
            try
            {
                result = await _stopLocalEngine();
            }
            catch (Exception ex)
            {
                return new(
                    LocalModelOperationOutcome.Failed,
                    $"Не удалось остановить llama-server: {ex.Message}");
            }

            if (result.Outcome == LocalEngineStopOutcome.CloudMode)
                return new(LocalModelOperationOutcome.CloudMode);

            if (result.Outcome == LocalEngineStopOutcome.Failed)
                return new(
                    LocalModelOperationOutcome.Failed,
                    result.ErrorMessage ?? "Не удалось остановить llama-server.");

            EngineState state = _getLocalEngineState();
            if (state is EngineState.Starting or EngineState.Running or EngineState.Stopping)
            {
                return new(
                    LocalModelOperationOutcome.Failed,
                    $"llama-server не остановлен (состояние: {state}).");
            }

            return new(LocalModelOperationOutcome.Succeeded);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new(LocalModelOperationOutcome.Failed, "Остановка llama-server отменена.");
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<LocalModelOperationResult> StartSdServerAsync(
        string executablePath,
        string modelsDirectory,
        int port,
        string? outputDirectory = null,
        CancellationToken cancellationToken = default,
        string? modelSpec = null)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_sdServerManager.State == StableDiffusionServerState.Starting)
            {
                return new(
                    LocalModelOperationOutcome.AlreadyRunning,
                    SdServerResult: new StableDiffusionServerStartResult(
                        true,
                        _sdServerManager.WebUiAvailable,
                        _sdServerManager.BaseAddress,
                        null));
            }

            if (_sdServerManager.State == StableDiffusionServerState.Running)
            {
                if (AreModelSpecsEquivalent(_sdServerManager.RunningModelSpec, modelSpec))
                {
                    return new(
                        LocalModelOperationOutcome.AlreadyRunning,
                        SdServerResult: new StableDiffusionServerStartResult(
                            true,
                            _sdServerManager.WebUiAvailable,
                            _sdServerManager.BaseAddress,
                            null));
                }

                // Сервер работает без модели или с другой моделью — перезапускаем его.
                string? stopMismatchError = await TryStopSdServerAfterOperationAsync();
                if (stopMismatchError is not null)
                {
                    return new(
                        LocalModelOperationOutcome.Failed,
                        $"sd-server работает с другой моделью или без модели; остановить его не удалось: {stopMismatchError}");
                }
            }

            if (StopOtherServerOnStart)
            {
                LocalModelOperationResult? stopEngineFailure = await StopLocalEngineForSwitchAsync();
                if (stopEngineFailure is not null)
                    return stopEngineFailure;
            }

            // llama-server остался на устройстве: sd-server должен освобождать VRAM
            // после каждого задания, иначе следующий decode llama-server падает с OOM.
            bool releaseWeightsAfterJob = HasActiveLocalEngineState();

            StableDiffusionServerStartResult result;
            try
            {
                result = await _sdServerManager.StartAsync(
                    executablePath,
                    modelsDirectory,
                    port,
                    outputDirectory,
                    cancellationToken,
                    modelSpec,
                    releaseWeightsAfterJob);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return new(LocalModelOperationOutcome.Failed, "Запуск sd-server отменён.");
            }
            catch (Exception ex)
            {
                return new(
                    LocalModelOperationOutcome.Failed,
                    $"Не удалось запустить sd-server: {ex.Message}");
            }

            if (!result.Started)
            {
                return new(
                    LocalModelOperationOutcome.Failed,
                    result.ErrorMessage ?? "Не удалось запустить sd-server.",
                    SdServerResult: result);
            }

            if (_sdServerManager.State != StableDiffusionServerState.Running)
            {
                return new(
                    LocalModelOperationOutcome.Failed,
                    $"sd-server не перешёл в состояние Running (состояние: {_sdServerManager.State}).",
                    SdServerResult: result);
            }

            return new(LocalModelOperationOutcome.Succeeded, SdServerResult: result);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new(LocalModelOperationOutcome.Failed, "Запуск sd-server отменён.");
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<LocalModelOperationResult> StopSdServerAsync(
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            try
            {
                await _sdServerManager.StopAsync();
            }
            catch (Exception ex)
            {
                return new(
                    LocalModelOperationOutcome.Failed,
                    $"Не удалось остановить sd-server: {ex.Message}");
            }

            if (_sdServerManager.State is
                StableDiffusionServerState.Starting or
                StableDiffusionServerState.Running or
                StableDiffusionServerState.Stopping)
            {
                return new(
                    LocalModelOperationOutcome.Failed,
                    $"sd-server не остановлен (состояние: {_sdServerManager.State}).");
            }

            return new(LocalModelOperationOutcome.Succeeded);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new(LocalModelOperationOutcome.Failed, "Остановка sd-server отменена.");
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Выполняет операцию с sd-server под одной блокировкой координатора.
    /// Если sd-server уже работает, он не перезапускается и не останавливается,
    /// а llama-server не трогается. Иначе sd-server запускается на время операции
    /// и останавливается после неё. При включённом <see cref="StopOtherServerOnStart"/>
    /// работавший llama-server останавливается перед запуском sd-server и
    /// восстанавливается из <see cref="LastLaunchSnapshot"/> после операции
    /// (в том числе при ошибке или отмене).
    /// </summary>
    public async Task<SdServerOperationResult<T>> ExecuteWithSdServerAsync<T>(
        SdServerLaunchParameters parameters,
        Func<Uri, CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentNullException.ThrowIfNull(operation);

        try
        {
            await _gate.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new(SdServerOperationOutcome.Cancelled, default, "Операция с sd-server отменена.");
        }

        try
        {
            if (_sdServerManager.State is
                StableDiffusionServerState.Starting or
                StableDiffusionServerState.Stopping)
            {
                return new(
                    SdServerOperationOutcome.Failed,
                    default,
                    $"sd-server сейчас занят (состояние: {_sdServerManager.State}).");
            }

            // Работавший sd-server перезапущен только ради освобождения VRAM:
            // после операции его не останавливаем, он остаётся в прежнем состоянии.
            bool restartedRunningSd = false;

            // Модель уже загружена в работающий sd-server, её могли выбрать в Web UI.
            // Спецификация запуска LAP не описывает текущую модель, поэтому
            // несовпадение с настройками не является поводом для перезапуска.
            string modelSpec = parameters.ModelSpec;
            if (_sdServerManager.State == StableDiffusionServerState.Running &&
                _sdServerManager.BaseAddress is { } runningAddress)
            {
                // Работающий sd-server держит веса в VRAM. Если рядом llama-server, его нужно
                // перезапустить: только при запуске передаётся освобождение весов после задания.
                bool needsWeightRelease = HasActiveLocalEngineState() &&
                    !_sdServerManager.ReleasesWeightsAfterJob;

                if (!needsWeightRelease)
                {
                    try
                    {
                        T existingValue = await operation(runningAddress, cancellationToken);
                        return new(SdServerOperationOutcome.Succeeded, existingValue);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        return new(SdServerOperationOutcome.Cancelled, default, "Генерация изображения отменена.");
                    }
                    catch (Exception ex)
                    {
                        return new(SdServerOperationOutcome.Failed, default, ex.Message);
                    }
                }

                // Перезапуск нужен только ради флага освобождения весов: если в настройках
                // модели нет, сохраняем модель, с которой сервер уже работал.
                if (string.IsNullOrWhiteSpace(modelSpec))
                    modelSpec = _sdServerManager.RunningModelSpec ?? string.Empty;

                string? stopMismatchError = await TryStopSdServerAfterOperationAsync();
                if (stopMismatchError is not null)
                {
                    return new(
                        SdServerOperationOutcome.Failed,
                        default,
                        $"sd-server запущен без освобождения VRAM после задания; перезапустить его не удалось: {stopMismatchError}");
                }

                restartedRunningSd = true;
            }

            bool llamaWasActive = HasActiveLocalEngineState();
            bool stoppedLlama = false;

            if (StopOtherServerOnStart && llamaWasActive)
            {
                LocalModelOperationResult? stopFailure = await StopLocalEngineForSwitchAsync(
                    forImageOperation: true);
                if (stopFailure is not null)
                {
                    return new(
                        SdServerOperationOutcome.Failed,
                        default,
                        stopFailure.ErrorMessage ?? "Не удалось остановить llama-server.");
                }

                stoppedLlama = true;
            }

            StableDiffusionServerStartResult startResult;
            try
            {
                startResult = await _sdServerManager.StartAsync(
                    parameters.ExecutablePath,
                    parameters.ModelsDirectory,
                    parameters.Port,
                    parameters.OutputDirectory,
                    cancellationToken,
                    modelSpec,
                    releaseWeightsAfterJob: HasActiveLocalEngineState());
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                string? restoreWarning = stoppedLlama
                    ? await RestoreLocalEngineAfterOperationAsync()
                    : null;
                return new(
                    SdServerOperationOutcome.Cancelled,
                    default,
                    CombineMessages("Генерация изображения отменена.", restoreWarning));
            }
            catch (Exception ex)
            {
                string? restoreWarning = stoppedLlama
                    ? await RestoreLocalEngineAfterOperationAsync()
                    : null;
                return new(
                    SdServerOperationOutcome.Failed,
                    default,
                    CombineMessages($"Не удалось запустить sd-server: {ex.Message}.", restoreWarning));
            }

            Uri? address = startResult.Address ?? _sdServerManager.BaseAddress;
            if (!startResult.Started ||
                _sdServerManager.State != StableDiffusionServerState.Running ||
                address is null)
            {
                string startError =
                    startResult.ErrorMessage ??
                    $"sd-server не запустился (состояние: {_sdServerManager.State}).";
                string? stopError = await TryStopSdServerAfterOperationAsync();
                string? restoreWarning = stoppedLlama
                    ? await RestoreLocalEngineAfterOperationAsync()
                    : null;
                return new(
                    SdServerOperationOutcome.Failed,
                    default,
                    CombineMessages(startError, stopError, restoreWarning));
            }

            T? value = default;
            Exception? operationError = null;
            bool cancelled = false;
            try
            {
                value = await operation(address, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                cancelled = true;
            }
            catch (Exception ex)
            {
                operationError = ex;
            }

            // sd-server запущен специально для этой операции — останавливаем его.
            // Работавший ранее сервер оставляем запущенным.
            string? sdStopError = restartedRunningSd
                ? null
                : await TryStopSdServerAfterOperationAsync();
            string? localRestoreError = stoppedLlama
                ? await RestoreLocalEngineAfterOperationAsync()
                : null;

            if (cancelled)
            {
                return new(
                    SdServerOperationOutcome.Cancelled,
                    default,
                    CombineMessages("Генерация изображения отменена.", sdStopError, localRestoreError));
            }

            if (operationError is not null)
            {
                return new(
                    SdServerOperationOutcome.Failed,
                    default,
                    CombineMessages(operationError.Message, sdStopError, localRestoreError));
            }

            // Операция успешна; ошибки очистки возвращаем как предупреждение.
            return new(
                SdServerOperationOutcome.Succeeded,
                value,
                CombineMessages(sdStopError, localRestoreError));
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Выполняет локальный процесс обработки изображения (например, upscale через sd-cli)
    /// под той же блокировкой, что и операции sd-server. Работающие серверы не останавливаются.
    /// </summary>
    public async Task<SdServerOperationResult<T>> ExecuteWithImageProcessAsync<T>(
        Func<CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(operation);

        try
        {
            await _gate.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new(SdServerOperationOutcome.Cancelled, default, "Операция обработки изображения отменена.");
        }

        try
        {
            try
            {
                T value = await operation(cancellationToken);
                return new(SdServerOperationOutcome.Succeeded, value);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return new(SdServerOperationOutcome.Cancelled, default, "Операция обработки изображения отменена.");
            }
            catch (Exception ex)
            {
                return new(SdServerOperationOutcome.Failed, default, ex.Message);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose()
    {
        _gate.Dispose();
    }

    private static bool AreModelSpecsEquivalent(string? left, string? right)
    {
        string first = left?.Trim() ?? string.Empty;
        string second = right?.Trim() ?? string.Empty;
        if (first.Length == 0 && second.Length == 0)
            return true;
        if (first.Length == 0 || second.Length == 0)
            return false;
        if (string.Equals(first, second, StringComparison.OrdinalIgnoreCase))
            return true;

        try
        {
            IReadOnlyList<string> firstArguments = NormalizeModelArguments(
                StableDiffusionCommandLine.ParseModelArguments(first));
            IReadOnlyList<string> secondArguments = NormalizeModelArguments(
                StableDiffusionCommandLine.ParseModelArguments(second));
            return firstArguments.SequenceEqual(secondArguments, StringComparer.OrdinalIgnoreCase);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static IReadOnlyList<string> NormalizeModelArguments(IReadOnlyList<string> arguments)
    {
        var normalized = new List<string>(arguments.Count);
        foreach (string argument in arguments)
        {
            if (argument.StartsWith('-'))
            {
                normalized.Add(argument.ToLowerInvariant());
                continue;
            }

            string value = argument;
            try
            {
                if (Path.IsPathRooted(value) || File.Exists(value))
                    value = Path.GetFullPath(value);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or System.Security.SecurityException)
            {
                // Оставляем исходное значение.
            }

            normalized.Add(value);
        }

        return normalized;
    }

    private static string? CombineMessages(params string?[] messages)
    {
        string[] present = messages
            .Where(message => !string.IsNullOrWhiteSpace(message))
            .Select(message => message!.Trim())
            .ToArray();
        return present.Length == 0 ? null : string.Join(" ", present);
    }

    private async Task<string?> TryStopSdServerAfterOperationAsync()
    {
        try
        {
            await _sdServerManager.StopAsync();
        }
        catch (Exception ex)
        {
            return $"Не удалось остановить sd-server после операции: {ex.Message}";
        }

        if (_sdServerManager.State is
            StableDiffusionServerState.Starting or
            StableDiffusionServerState.Running or
            StableDiffusionServerState.Stopping)
        {
            return $"sd-server не остановлен после операции (состояние: {_sdServerManager.State}).";
        }

        return null;
    }

    private async Task<string?> RestoreLocalEngineAfterOperationAsync()
    {
        LocalEngineLaunchSnapshot? snapshot = LastLaunchSnapshot;
        if (snapshot is null)
            return "Не удалось восстановить llama-server: нет сохранённого снимка успешного запуска.";

        try
        {
            LocalEngineStartResult result = await _startLocalEngine(snapshot.Request);
            if (result.Outcome is LocalEngineStartOutcome.Started or LocalEngineStartOutcome.AlreadyRunning)
                return null;

            return "Не удалось восстановить llama-server: " +
                (result.ErrorMessage ?? "движок не подтвердил готовность.");
        }
        catch (Exception ex)
        {
            return $"Не удалось восстановить llama-server: {ex.Message}";
        }
    }

    private LocalModelOperationResult MapEngineStartResult(
        LocalEngineStartResult result,
        LocalEngineLaunchRequest request,
        bool updateSnapshot)
    {
        switch (result.Outcome)
        {
            case LocalEngineStartOutcome.Started:
                if (updateSnapshot)
                {
                    Volatile.Write(
                        ref _lastLaunchSnapshot,
                        new LocalEngineLaunchSnapshot(
                            request,
                            DateTimeOffset.UtcNow));
                }
                return new(LocalModelOperationOutcome.Succeeded, EngineResult: result);
            case LocalEngineStartOutcome.NotReady:
                return new(
                    LocalModelOperationOutcome.Failed,
                    result.ErrorMessage ??
                        "llama-server запущен, но готовность API не подтверждена; снимок запуска не обновлён.",
                    EngineResult: result);
            case LocalEngineStartOutcome.AlreadyRunning:
                return new(LocalModelOperationOutcome.AlreadyRunning, EngineResult: result);
            case LocalEngineStartOutcome.CloudMode:
                return new(
                    LocalModelOperationOutcome.CloudMode,
                    result.ErrorMessage ?? "В режиме Cloud локальный движок не запускается.",
                    EngineResult: result);
            default:
                return new(
                    LocalModelOperationOutcome.Failed,
                    result.ErrorMessage ?? "Не удалось запустить llama-server.",
                    EngineResult: result);
        }
    }

    private bool HasActiveLocalEngineState()
    {
        EngineState state = _getLocalEngineState();
        return state is EngineState.Starting or EngineState.Running or EngineState.Stopping;
    }

    private async Task<LocalModelOperationResult?> StopSdServerForSwitchAsync()
    {
        StableDiffusionServerState state = _sdServerManager.State;
        if (state is not (
            StableDiffusionServerState.Starting or
            StableDiffusionServerState.Running or
            StableDiffusionServerState.Stopping))
        {
            return null;
        }

        try
        {
            await _sdServerManager.StopAsync();
        }
        catch (Exception ex)
        {
            return new(
                LocalModelOperationOutcome.Failed,
                $"Не удалось остановить sd-server перед запуском llama-server: {ex.Message}");
        }

        if (_sdServerManager.State is
            StableDiffusionServerState.Starting or
            StableDiffusionServerState.Running or
            StableDiffusionServerState.Stopping)
        {
            return new(
                LocalModelOperationOutcome.Failed,
                $"sd-server не остановлен перед запуском llama-server (состояние: {_sdServerManager.State}).");
        }

        return null;
    }

    private async Task<LocalModelOperationResult?> StopLocalEngineForSwitchAsync(
        bool forImageOperation = false)
    {
        EngineState state = _getLocalEngineState();
        if (state is not (EngineState.Starting or EngineState.Running or EngineState.Stopping))
            return null;

        LocalEngineStopResult result;
        try
        {
            result = forImageOperation && _stopLocalEngineForImageOperation is not null
                ? await _stopLocalEngineForImageOperation()
                : await _stopLocalEngine();
        }
        catch (Exception ex)
        {
            return new(
                LocalModelOperationOutcome.Failed,
                $"Не удалось остановить llama-server перед запуском sd-server: {ex.Message}");
        }

        if (result.Outcome == LocalEngineStopOutcome.Failed)
        {
            return new(
                LocalModelOperationOutcome.Failed,
                "Не удалось остановить llama-server перед запуском sd-server: " +
                (result.ErrorMessage ?? "неизвестная ошибка") + ".");
        }

        if (result.Outcome == LocalEngineStopOutcome.CloudMode)
        {
            return new(
                LocalModelOperationOutcome.Failed,
                "llama-server не остановлен: включён режим Cloud; запуск sd-server отменён.");
        }

        EngineState stateAfterStop = _getLocalEngineState();
        if (stateAfterStop is EngineState.Starting or EngineState.Running or EngineState.Stopping)
        {
            return new(
                LocalModelOperationOutcome.Failed,
                $"llama-server не остановлен перед запуском sd-server (состояние: {stateAfterStop}).");
        }

        return null;
    }
}
