using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;

namespace LAP.Models.Images;

public sealed class StableDiffusionProcess
{
    private const int MaxRememberedLines = 15;
    private readonly object _gate = new();
    private Process? _process;

    public event EventHandler<ImageGenerationProgressEventArgs>? ProgressChanged;

    public async Task<ImageGenerationResult> GenerateAsync(
        StableDiffusionLaunchRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ExecutablePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Generation.ModelPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Generation.Prompt);

        string outputDirectory = request.Generation.OutputDirectory;
        if (string.IsNullOrWhiteSpace(outputDirectory))
        {
            throw new ArgumentException("Не задан каталог сохранения изображений.", nameof(request));
        }

        try
        {
            Directory.CreateDirectory(outputDirectory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return new ImageGenerationResult([], $"Не удалось создать каталог изображений: {ex.Message}", false);
        }

        int total = Math.Max(1, request.Generation.Count);
        var files = new List<string>();
        string runStamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmssfff", CultureInfo.InvariantCulture);

        for (int index = 0; index < total; index++)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return new ImageGenerationResult(files, "Генерация отменена.", true);
            }

            string outputPath = Path.Combine(outputDirectory, $"image-{runStamp}-{index + 1}.png");
            DeleteFileIfExists(outputPath);

            IReadOnlyList<string> arguments;
            try
            {
                arguments = StableDiffusionCommandLine.BuildArguments(request.Generation, outputPath, index);
            }
            catch (ArgumentException ex)
            {
                return new ImageGenerationResult(files, ex.Message, false);
            }

            var start = new ProcessStartInfo
            {
                FileName = request.ExecutablePath,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            foreach (string argument in arguments)
            {
                start.ArgumentList.Add(argument);
            }

            var recentLines = new Queue<string>();
            using var process = new Process { StartInfo = start, EnableRaisingEvents = true };
            lock (_gate)
            {
                _process = process;
            }

            DataReceivedEventHandler onData = (_, e) =>
            {
                if (string.IsNullOrWhiteSpace(e.Data))
                {
                    return;
                }

                string line = e.Data.Trim();
                lock (recentLines)
                {
                    recentLines.Enqueue(line);
                    while (recentLines.Count > MaxRememberedLines)
                    {
                        recentLines.Dequeue();
                    }
                }

                ReportOutputLine(line, index, total);
            };
            process.OutputDataReceived += onData;
            process.ErrorDataReceived += onData;

            try
            {
                try
                {
                    process.Start();
                }
                catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
                {
                    return new ImageGenerationResult(
                        files,
                        $"Не удалось запустить stable-diffusion.cpp: {ex.Message}",
                        false);
                }

                process.BeginOutputReadLine();
                process.BeginErrorReadLine();

                try
                {
                    await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    KillProcess(process);
                    DeleteFileIfExists(outputPath);
                    return new ImageGenerationResult(files, "Генерация отменена.", true);
                }

                // Дожидаемся завершения асинхронного чтения stdout/stderr.
                process.WaitForExit();
                int exitCode = process.ExitCode;

                if (exitCode != 0)
                {
                    string detail = GetRecentLines(recentLines);
                    DeleteFileIfExists(outputPath);
                    string message = $"stable-diffusion.cpp завершился с кодом {exitCode}.";
                    if (detail.Length > 0)
                    {
                        message += " " + detail;
                    }
                    return new ImageGenerationResult(files, message, false);
                }

                var outputInfo = new FileInfo(outputPath);
                if (!outputInfo.Exists || outputInfo.Length == 0)
                {
                    string detail = GetRecentLines(recentLines);
                    string message =
                        $"stable-diffusion.cpp завершился без ошибки, но файл изображения не создан: {outputPath}";
                    if (detail.Length > 0)
                    {
                        message += " " + detail;
                    }
                    return new ImageGenerationResult(files, message, false);
                }

                files.Add(outputPath);
                ProgressChanged?.Invoke(
                    this,
                    new ImageGenerationProgressEventArgs(index + 1, total, $"Изображение готово ({index + 1}/{total})."));
            }
            finally
            {
                lock (_gate)
                {
                    _process = null;
                }
            }
        }

        return new ImageGenerationResult(files, null, false);
    }

    /// <summary>
    /// Запускает standalone upscale ESRGAN (sd-cli -M upscale) для одного файла.
    /// Исходное изображение не изменяется; результат записывается в outputPath.
    /// </summary>
    public async Task<ImageGenerationResult> UpscaleAsync(
        string executablePath,
        string inputImagePath,
        string upscaleModelPath,
        int repeats,
        int tileSize,
        string outputPath,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(executablePath))
            return new ImageGenerationResult(Array.Empty<string>(), "Не указан путь к sd-cli.exe для upscale.", false);
        if (!File.Exists(executablePath))
            return new ImageGenerationResult(Array.Empty<string>(), $"Файл sd-cli не найден: {executablePath}", false);

        IReadOnlyList<string> arguments;
        try
        {
            arguments = StableDiffusionCommandLine.BuildUpscaleArguments(
                inputImagePath,
                upscaleModelPath,
                repeats,
                tileSize,
                outputPath);
        }
        catch (ArgumentException ex)
        {
            return new ImageGenerationResult(Array.Empty<string>(), ex.Message, false);
        }

        var start = new ProcessStartInfo
        {
            FileName = executablePath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(executablePath) ?? string.Empty
        };
        foreach (string argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        var recentLines = new Queue<string>();
        using var process = new Process { StartInfo = start, EnableRaisingEvents = true };
        lock (_gate)
        {
            _process = process;
        }

        DataReceivedEventHandler onData = (_, e) =>
        {
            if (string.IsNullOrWhiteSpace(e.Data))
                return;

            string line = e.Data.Trim();
            lock (recentLines)
            {
                recentLines.Enqueue(line);
                while (recentLines.Count > MaxRememberedLines)
                    recentLines.Dequeue();
            }

            ProgressChanged?.Invoke(
                this,
                new ImageGenerationProgressEventArgs(1, 1, line.Length > 300 ? line[..300] + "…" : line));
        };
        process.OutputDataReceived += onData;
        process.ErrorDataReceived += onData;

        try
        {
            try
            {
                process.Start();
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
            {
                DeleteFileIfExists(outputPath);
                return new ImageGenerationResult(
                    Array.Empty<string>(),
                    $"Не удалось запустить stable-diffusion.cpp: {ex.Message}",
                    false);
            }

            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            try
            {
                await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                KillProcess(process);
                DeleteFileIfExists(outputPath);
                return new ImageGenerationResult(Array.Empty<string>(), "Upscale отменён.", true);
            }

            process.WaitForExit();
            int exitCode = process.ExitCode;
            if (exitCode != 0)
            {
                string detail = GetRecentLines(recentLines);
                DeleteFileIfExists(outputPath);
                string message = $"stable-diffusion.cpp завершился с кодом {exitCode}.";
                if (detail.Length > 0)
                    message += " " + detail;
                return new ImageGenerationResult(Array.Empty<string>(), message, false);
            }

            var outputInfo = new FileInfo(outputPath);
            if (!outputInfo.Exists || outputInfo.Length == 0)
            {
                string detail = GetRecentLines(recentLines);
                string message = $"Upscale завершился без ошибки, но файл не создан: {outputPath}";
                if (detail.Length > 0)
                    message += " " + detail;
                DeleteFileIfExists(outputPath);
                return new ImageGenerationResult(Array.Empty<string>(), message, false);
            }

            return new ImageGenerationResult(new[] { outputPath }, null, false);
        }
        finally
        {
            lock (_gate)
            {
                _process = null;
            }
        }
    }

    public void Cancel()
    {
        Process? process;
        lock (_gate)
        {
            process = _process;
        }

        if (process is not null)
        {
            KillProcess(process);
        }
    }

    private static void KillProcess(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            // Процесс уже завершился.
        }
    }

    private static void DeleteFileIfExists(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Не мешаем сообщить об основной ошибке генерации.
        }
    }

    private static string GetRecentLines(Queue<string> lines)
    {
        string[] snapshot;
        lock (lines)
        {
            snapshot = lines.ToArray();
        }

        var meaningful = new List<string>();
        for (int index = snapshot.Length - 1; index >= 0 && meaningful.Count < 2; index--)
        {
            string line = snapshot[index].Trim();
            if (line.Length == 0)
            {
                continue;
            }

            if (line.Length > 300)
            {
                line = line[..300] + "…";
            }
            meaningful.Insert(0, line);
        }

        return string.Join(" | ", meaningful);
    }

    private void ReportOutputLine(string line, int completedImages, int totalImages)
    {
        string message = line.Length > 300 ? line[..300] + "…" : line;
        ProgressChanged?.Invoke(
            this,
            new ImageGenerationProgressEventArgs(completedImages, totalImages, message));
    }
}
