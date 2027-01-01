
using LAP.Models.Engines.Common;
using System.Diagnostics;
using System.Globalization;
using System.IO;

namespace LAP.Models.Engines;

public sealed class LlamaCppProcessManager : IInferenceEngine
{
    private readonly SemaphoreSlim _operationLock = new(1, 1);
    private readonly object _stateLock = new();

    private Process? _process;
    private EngineState _state = EngineState.Stopped;

    public EngineState State
    {
        get
        {
            lock (_stateLock)
            {
                return _state;
            }
        }
    }

    public event EventHandler<EngineStateChangedEventArgs>? StateChanged;
    public event EventHandler<EngineOutputEventArgs>? OutputReceived;

    public async Task StartAsync(
        EngineLaunchOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);

        ArgumentException.ThrowIfNullOrWhiteSpace(options.ExecutablePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.ModelPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.Host);

        if (!File.Exists(options.ExecutablePath))
            throw new FileNotFoundException(
                "Не найден исполняемый файл llama.cpp.",
                options.ExecutablePath);

        if (!File.Exists(options.ModelPath))
            throw new FileNotFoundException(
                "Не найдена GGUF-модель.",
                options.ModelPath);

        if (options.Port is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(options.Port));

        if (options.ContextSize <= 0)
            throw new ArgumentOutOfRangeException(nameof(options.ContextSize));

        if (options.GpuLayers < -1)
            throw new ArgumentOutOfRangeException(nameof(options.GpuLayers));

        ArgumentNullException.ThrowIfNull(options.AdditionalArguments);

        IReadOnlyList<string> conflictingArguments =
            LlamaLaunchArguments.FindConflicts(options.AdditionalArguments);
        if (conflictingArguments.Count > 0)
        {
            throw new ArgumentException(
                "AdditionalArguments содержат параметры, которыми управляет LAP: " +
                string.Join(", ", conflictingArguments) + ".",
                nameof(options));
        }

        await _operationLock.WaitAsync(cancellationToken);

        try
        {
            if (_process is { HasExited: false })
                throw new InvalidOperationException(
                    "Движок уже запущен.");

            if (_process is not null)
            {
                _process.Dispose();
                _process = null;
            }

            SetState(EngineState.Starting);

            var startInfo = new ProcessStartInfo
            {
                FileName = Path.GetFullPath(options.ExecutablePath),

                WorkingDirectory = Path.GetDirectoryName(
                    Path.GetFullPath(options.ExecutablePath))
                    ?? Environment.CurrentDirectory,

                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            startInfo.ArgumentList.Add("-m");
            startInfo.ArgumentList.Add(Path.GetFullPath(options.ModelPath));

            startInfo.ArgumentList.Add("-c");
            startInfo.ArgumentList.Add(
                options.ContextSize.ToString(CultureInfo.InvariantCulture));

            startInfo.ArgumentList.Add("-ngl");
            startInfo.ArgumentList.Add(
                options.GpuLayers.ToString(CultureInfo.InvariantCulture));

            startInfo.ArgumentList.Add("--host");
            startInfo.ArgumentList.Add(options.Host);

            startInfo.ArgumentList.Add("--port");
            startInfo.ArgumentList.Add(
                options.Port.ToString(CultureInfo.InvariantCulture));

            foreach (string argument in options.AdditionalArguments)
            {
                ArgumentNullException.ThrowIfNull(argument);
                startInfo.ArgumentList.Add(argument);
            }

            var process = new Process
            {
                StartInfo = startInfo
            };

            process.OutputDataReceived += (_, e) =>
            {
                if (e.Data is not null)
                    RaiseOutput(e.Data, false);
            };

            process.ErrorDataReceived += (_, e) =>
            {
                if (e.Data is not null)
                    RaiseOutput(e.Data, true);
            };

            bool started = false;

            try
            {
                _process = process;

                if (!process.Start())
                    throw new InvalidOperationException(
                        "Не удалось запустить llama-server.");

                started = true;

                process.BeginOutputReadLine();
                process.BeginErrorReadLine();

                SetState(EngineState.Running);

                // Отслеживаем завершение независимо от UI.
                _ = MonitorProcessAsync(process);
            }
            catch
            {
                if (started)
                {
                    try
                    {
                        if (!process.HasExited)
                            process.Kill(entireProcessTree: true);

                        await process.WaitForExitAsync();
                    }
                    catch (InvalidOperationException)
                    {
                        // Процесс уже завершился.
                    }
                }

                if (ReferenceEquals(_process, process))
                    _process = null;

                process.Dispose();

                SetState(EngineState.Faulted);
                throw;
            }
        }
        finally
        {
            _operationLock.Release();
        }
    }

    public async Task StopAsync(
        CancellationToken cancellationToken = default)
    {
        await _operationLock.WaitAsync(cancellationToken);

        try
        {
            if (_process is null)
            {
                SetState(EngineState.Stopped);
                return;
            }

            Process process = _process;

            if (!process.HasExited)
            {
                SetState(EngineState.Stopping);

                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException)
                {
                    // Процесс успел завершиться самостоятельно.
                }

                // Дожидаемся завершения, даже если токен отменён.
                await process.WaitForExitAsync();
            }

            int exitCode = process.ExitCode;

            if (ReferenceEquals(_process, process))
                _process = null;

            process.Dispose();

            SetState(
                exitCode == 0 || State == EngineState.Stopping
                    ? EngineState.Stopped
                    : EngineState.Faulted);
        }
        finally
        {
            _operationLock.Release();
        }
    }

    private async Task MonitorProcessAsync(Process process)
    {
        try
        {
            await process.WaitForExitAsync();
            process.WaitForExit();
        }
        catch (ObjectDisposedException)
        {
            return;
        }
        catch (InvalidOperationException)
        {
            return;
        }

        await _operationLock.WaitAsync();

        try
        {
            if (!ReferenceEquals(_process, process))
                return;

            int exitCode = process.ExitCode;

            _process = null;
            process.Dispose();

            SetState(
                exitCode == 0
                    ? EngineState.Stopped
                    : EngineState.Faulted);
        }
        finally
        {
            _operationLock.Release();
        }
    }

    private void SetState(EngineState newState)
    {
        EngineState previousState;

        lock (_stateLock)
        {
            previousState = _state;

            if (previousState == newState)
                return;

            _state = newState;
        }

        var args = new EngineStateChangedEventArgs(
            previousState,
            newState);

        if (StateChanged is null)
            return;

        foreach (EventHandler<EngineStateChangedEventArgs> handler
                 in StateChanged.GetInvocationList())
        {
            try
            {
                handler(this, args);
            }
            catch
            {
                // Ошибка подписчика не должна ломать движок.
            }
        }
    }

    private void RaiseOutput(string message, bool isError)
    {
        if (OutputReceived is null)
            return;

        var args = new EngineOutputEventArgs(message, isError);

        foreach (EventHandler<EngineOutputEventArgs> handler
                 in OutputReceived.GetInvocationList())
        {
            try
            {
                handler(this, args);
            }
            catch
            {
                // Ошибка подписчика не должна останавливать чтение вывода.
            }
        }
    }
}
