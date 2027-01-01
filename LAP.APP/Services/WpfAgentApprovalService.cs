using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using LAP.Agent;
using System.IO;
namespace LAP.APP.Services;

internal sealed class WpfAgentApprovalService : IAgentApprovalService
{
    private readonly Window _owner;
    private readonly IReadOnlyList<string> _allowedRoots;
    private readonly string _primaryRoot;
    private readonly Func<string?>? _powerShellWorkingDirectoryProvider;

    public WpfAgentApprovalService(
        Window owner,
        IEnumerable<string> allowedRoots,
        Func<string?>? powerShellWorkingDirectoryProvider = null)
    {
        _owner = owner ?? throw new ArgumentNullException(nameof(owner));
        ArgumentNullException.ThrowIfNull(allowedRoots);
        _powerShellWorkingDirectoryProvider = powerShellWorkingDirectoryProvider;

        var normalized = new List<string>();
        var seen = new HashSet<string>(OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal);

        foreach (string root in allowedRoots)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(root);
            string fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            if (seen.Add(fullPath))
                normalized.Add(fullPath);
        }

        if (normalized.Count == 0)
            throw new ArgumentException("At least one allowed root directory is required.", nameof(allowedRoots));

        _allowedRoots = normalized;
        _primaryRoot = normalized[0];
    }

    public async Task<bool> RequestApprovalAsync(
        AgentToolApprovalRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        if (string.Equals(request.Tool.Name, PowerShellTools.RunCommandToolName, StringComparison.OrdinalIgnoreCase))
            return await RequestPowerShellApprovalAsync(request, cancellationToken).ConfigureAwait(false);

        string operation = request.Tool.Name switch
        {
            "CreateFile" => "Создание файла",
            "EditFile" => "Изменение файла",
            _ => "Запись файла"
        };
        string? path = TryGetPath(request.Call.ArgumentsJson);
        string? expectedHash = TryGetString(request.Call.ArgumentsJson, "expected_sha256");
        if (path is null)
            return false;

        string fullPath;
        try
        {
            fullPath = ResolveDisplayPath(path);
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or NotSupportedException or UnauthorizedAccessException)
        {
            return false;
        }

        string fileName = path is null ? "неизвестный файл" : Path.GetFileName(path);
        string warning = request.Tool.Name == "EditFile"
            ? $"\n\nВнимание: содержимое существующего файла будет заменено.{(expectedHash is null ? string.Empty : $"\nОжидаемый SHA-256: {expectedHash}")}"
            : "\n\nСуществующие файлы не перезаписываются.";
        string message = $"{operation}: {fileName}\n\nПолный путь:\n{fullPath}{warning}\n\nРазрешить эту операцию?";

        return await ShowConfirmationDialogAsync(
            "Подтверждение записи Agent",
            message,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> RequestPowerShellApprovalAsync(
        AgentToolApprovalRequest request,
        CancellationToken cancellationToken)
    {
        string? command = TryGetString(request.Call.ArgumentsJson, "command");
        if (string.IsNullOrWhiteSpace(command))
            return false;

        string? requestedWorkingDirectory = TryGetString(request.Call.ArgumentsJson, "working_directory");
        string workingDirectory;
        try
        {
            string baseDirectory = _powerShellWorkingDirectoryProvider?.Invoke() ?? _primaryRoot;
            if (string.IsNullOrWhiteSpace(requestedWorkingDirectory))
            {
                workingDirectory = baseDirectory;
            }
            else
            {
                workingDirectory = Path.GetFullPath(
                    Path.IsPathRooted(requestedWorkingDirectory)
                        ? requestedWorkingDirectory
                        : Path.Combine(baseDirectory, requestedWorkingDirectory));

                if (!_allowedRoots.Any(root => IsSameOrDescendant(root, workingDirectory)))
                {
                    throw new UnauthorizedAccessException(
                        "Working directory is outside the configured Agent allowed directories.");
                }
            }
        }
        catch (Exception exception) when (
            exception is ArgumentException or IOException or NotSupportedException or UnauthorizedAccessException)
        {
            return false;
        }

        (string CommandName, IReadOnlyList<string> Arguments) parsed =
            PowerShellCommandClassifier.ParseCommandLine(command);

        string commandName = parsed.CommandName;
        if (string.IsNullOrWhiteSpace(commandName) ||
            commandName is "&" or "." or ";" or "|" or "(" or ")" or "{" or "}")
        {
            commandName = command;
        }

        string argumentsText = parsed.Arguments.Count == 0
            ? "(нет)"
            : string.Join(" ", parsed.Arguments);

        string message =
            "Agent запрашивает выполнение PowerShell-команды.\n\n" +
            $"Команда:\n{TruncateForDialog(commandName, 1_000)}\n\n" +
            $"Аргументы:\n{TruncateForDialog(argumentsText, 3_000)}\n\n" +
            $"Рабочая директория:\n{workingDirectory}\n\n" +
            "Команда не входит в список автоматически разрешённых. Разрешить выполнение?";

        return await ShowConfirmationDialogAsync(
            "Подтверждение команды Agent",
            message,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> ShowConfirmationDialogAsync(
        string title,
        string message,
        CancellationToken cancellationToken)
    {
        return await _owner.Dispatcher.InvokeAsync(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var dialog = new Window
            {
                Title = title,
                Owner = _owner,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                SizeToContent = SizeToContent.WidthAndHeight,
                ResizeMode = ResizeMode.NoResize,
                ShowInTaskbar = false,
                MinWidth = 480,
                MaxWidth = 720
            };

            var approveButton = new Button
            {
                Content = "Разрешить",
                MinWidth = 110,
                Margin = new Thickness(0, 0, 8, 0),
                IsDefault = true
            };
            var denyButton = new Button
            {
                Content = "Отказать",
                MinWidth = 110,
                IsCancel = true
            };
            approveButton.Click += (_, _) => dialog.DialogResult = true;
            denyButton.Click += (_, _) => dialog.DialogResult = false;

            var buttons = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 18, 0, 0)
            };
            buttons.Children.Add(approveButton);
            buttons.Children.Add(denyButton);

            var content = new StackPanel { Margin = new Thickness(20) };
            content.Children.Add(new TextBlock
            {
                Text = message,
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = 680
            });
            content.Children.Add(buttons);
            dialog.Content = content;

            using CancellationTokenRegistration registration = cancellationToken.Register(() =>
                _owner.Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (dialog.IsVisible)
                        dialog.Close();
                })));

            return dialog.ShowDialog() == true;
        }).Task.ConfigureAwait(false);
    }

    private string ResolveDisplayPath(string requestedPath)
    {
        string fullPath = Path.GetFullPath(
            Path.IsPathRooted(requestedPath)
                ? requestedPath
                : Path.Combine(_primaryRoot, requestedPath));

        if (!_allowedRoots.Any(root => IsSameOrDescendant(root, fullPath)))
        {
            throw new UnauthorizedAccessException(
                "Approval target is outside the configured Agent allowed directories.");
        }

        return fullPath;
    }

    private static bool IsSameOrDescendant(string ancestor, string path)
    {
        StringComparison comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        string relative = Path.GetRelativePath(ancestor, path);
        return relative == "." ||
               (!Path.IsPathRooted(relative) &&
                relative != ".." &&
                !relative.StartsWith(".." + Path.DirectorySeparatorChar, comparison) &&
                !relative.StartsWith(".." + Path.AltDirectorySeparatorChar, comparison));
    }

    private static string TruncateForDialog(string value, int maximumLength)
    {
        return value.Length <= maximumLength
            ? value
            : value[..maximumLength] + "…";
    }

    private static string? TryGetPath(string argumentsJson)
        => TryGetString(argumentsJson, "path");

    private static string? TryGetString(string argumentsJson, string propertyName)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(argumentsJson);
            return document.RootElement.TryGetProperty(propertyName, out JsonElement value) &&
                   value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
