using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace LAP.Agent;

/// <summary>Host-owned limits and allowed roots for PowerShell tools.</summary>
public sealed class PowerShellToolOptions
{
    public PowerShellToolOptions(
        IEnumerable<string> allowedRootDirectories,
        TimeSpan? commandTimeout = null,
        int maxOutputCharacters = 3_000,
        string? powerShellExecutablePath = null,
        IEnumerable<string>? extraAutoApprovedCommands = null)
    {
        ArgumentNullException.ThrowIfNull(allowedRootDirectories);

        AllowedRootDirectories = Array.AsReadOnly(
            FileSystemTools.NormalizeAllowedRoots(allowedRootDirectories).ToArray());

        CommandTimeout = commandTimeout ?? TimeSpan.FromSeconds(30);
        if (CommandTimeout <= TimeSpan.Zero || CommandTimeout > TimeSpan.FromMinutes(10))
            throw new ArgumentOutOfRangeException(nameof(commandTimeout));

        if (maxOutputCharacters is < 256 or > 30_000)
            throw new ArgumentOutOfRangeException(nameof(maxOutputCharacters));

        MaxOutputCharacters = maxOutputCharacters;
        PowerShellExecutablePath = string.IsNullOrWhiteSpace(powerShellExecutablePath)
            ? null
            : powerShellExecutablePath.Trim();

        var extra = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (extraAutoApprovedCommands is not null)
        {
            foreach (string raw in extraAutoApprovedCommands)
            {
                if (string.IsNullOrWhiteSpace(raw))
                    continue;
                string token = raw.Trim();
                if (token.Length > 64 || !IsValidExtraCommandToken(token))
                    continue;
                if (seen.Add(token))
                    extra.Add(token);
            }
        }

        ExtraAutoApprovedCommands = Array.AsReadOnly(extra.ToArray());
    }

    public IReadOnlyList<string> AllowedRootDirectories { get; }
    public TimeSpan CommandTimeout { get; }
    public int MaxOutputCharacters { get; }
    public string? PowerShellExecutablePath { get; }
    public IReadOnlyList<string> ExtraAutoApprovedCommands { get; }

    private static bool IsValidExtraCommandToken(string token)
    {
        foreach (char character in token)
        {
            if (!char.IsLetterOrDigit(character) && character is not ('-' or '_' or '.'))
                return false;
        }

        return true;
    }
}

/// <summary>Result of classifying one PowerShell command against the base whitelist and argument rules.</summary>
public sealed record PowerShellCommandDecision(
    AgentToolPermission Permission,
    string Reason,
    string CommandName,
    IReadOnlyList<string> Arguments);

/// <summary>
/// Base command classifier: simple read-only commands from a small whitelist may run automatically;
/// other commands require approval; forbidden commands and unsafe path arguments are denied.
/// This is intentionally a small base policy, not a full PowerShell parser or sandbox.
/// </summary>
public sealed class PowerShellCommandClassifier
{
    private readonly IReadOnlyList<string> _allowedRoots;

    private enum AllowedCommandKind
    {
        GetChildItem,
        GetLocation,
        TestPath,
        ResolvePath,
        GetContent,
        GetItem,
        SelectString,
        GetDate,
        GetProcess,
        GetCommand,
        GetHelp,
        GetFileHash,
        SelectObject,
        SortObject,
        MeasureObject,
        Git
    }

    private enum ParameterValueKind
    {
        Switch,
        Path,
        LiteralPath,
        Filter,
        PatternList,
        PositiveInteger,
        NonNegativeInteger,
        EncodingName,
        PathType,
        Pattern,
        Delimiter,
        Text,
        Algorithm
    }

    private static readonly Dictionary<string, AllowedCommandKind> AllowedCommandAliases =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["Get-ChildItem"] = AllowedCommandKind.GetChildItem,
            ["gci"] = AllowedCommandKind.GetChildItem,
            ["ls"] = AllowedCommandKind.GetChildItem,
            ["dir"] = AllowedCommandKind.GetChildItem,

            ["Get-Location"] = AllowedCommandKind.GetLocation,
            ["pwd"] = AllowedCommandKind.GetLocation,
            ["gl"] = AllowedCommandKind.GetLocation,

            ["Test-Path"] = AllowedCommandKind.TestPath,

            ["Resolve-Path"] = AllowedCommandKind.ResolvePath,
            ["rvpa"] = AllowedCommandKind.ResolvePath,

            ["Get-Content"] = AllowedCommandKind.GetContent,
            ["gc"] = AllowedCommandKind.GetContent,
            ["cat"] = AllowedCommandKind.GetContent,
            ["type"] = AllowedCommandKind.GetContent,

            ["Get-Item"] = AllowedCommandKind.GetItem,
            ["gi"] = AllowedCommandKind.GetItem,

            ["Select-String"] = AllowedCommandKind.SelectString,
            ["sls"] = AllowedCommandKind.SelectString,

            ["Get-Date"] = AllowedCommandKind.GetDate,

            ["Get-Process"] = AllowedCommandKind.GetProcess,
            ["ps"] = AllowedCommandKind.GetProcess,
            ["gps"] = AllowedCommandKind.GetProcess,

            ["Get-Command"] = AllowedCommandKind.GetCommand,
            ["gcm"] = AllowedCommandKind.GetCommand,

            ["Get-Help"] = AllowedCommandKind.GetHelp,
            ["help"] = AllowedCommandKind.GetHelp,
            ["man"] = AllowedCommandKind.GetHelp,

            ["Get-FileHash"] = AllowedCommandKind.GetFileHash,

            ["Select-Object"] = AllowedCommandKind.SelectObject,
            ["select"] = AllowedCommandKind.SelectObject,

            ["Sort-Object"] = AllowedCommandKind.SortObject,
            ["sort"] = AllowedCommandKind.SortObject,

            ["Measure-Object"] = AllowedCommandKind.MeasureObject,
            ["measure"] = AllowedCommandKind.MeasureObject,

            ["git"] = AllowedCommandKind.Git
        };

    private static readonly HashSet<string> AllowedGitSubcommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "status", "log", "diff", "show", "rev-parse", "ls-files", "ls-tree",
        "describe", "blame", "grep", "shortlog"
    };

    private static readonly HashSet<string> AllowedHashAlgorithms = new(StringComparer.OrdinalIgnoreCase)
    {
        "MD5", "SHA1", "SHA256", "SHA384", "SHA512"
    };

    private static readonly Dictionary<AllowedCommandKind, Dictionary<string, ParameterValueKind>> CommandParameters =
        new()
        {
            [AllowedCommandKind.GetChildItem] = new(StringComparer.OrdinalIgnoreCase)
            {
                ["-Path"] = ParameterValueKind.Path,
                ["-LiteralPath"] = ParameterValueKind.LiteralPath,
                ["-Filter"] = ParameterValueKind.Filter,
                ["-Include"] = ParameterValueKind.PatternList,
                ["-Exclude"] = ParameterValueKind.PatternList,
                ["-Recurse"] = ParameterValueKind.Switch,
                ["-Depth"] = ParameterValueKind.NonNegativeInteger,
                ["-Force"] = ParameterValueKind.Switch,
                ["-Name"] = ParameterValueKind.Switch,
                ["-File"] = ParameterValueKind.Switch,
                ["-Directory"] = ParameterValueKind.Switch,
                ["-Hidden"] = ParameterValueKind.Switch,
                ["-ReadOnly"] = ParameterValueKind.Switch,
                ["-System"] = ParameterValueKind.Switch
            },
            [AllowedCommandKind.GetLocation] = new(StringComparer.OrdinalIgnoreCase),
            [AllowedCommandKind.TestPath] = new(StringComparer.OrdinalIgnoreCase)
            {
                ["-Path"] = ParameterValueKind.Path,
                ["-LiteralPath"] = ParameterValueKind.LiteralPath,
                ["-PathType"] = ParameterValueKind.PathType,
                ["-IsValid"] = ParameterValueKind.Switch,
                ["-Filter"] = ParameterValueKind.Filter,
                ["-Include"] = ParameterValueKind.PatternList,
                ["-Exclude"] = ParameterValueKind.PatternList
            },
            [AllowedCommandKind.ResolvePath] = new(StringComparer.OrdinalIgnoreCase)
            {
                ["-Path"] = ParameterValueKind.Path,
                ["-LiteralPath"] = ParameterValueKind.LiteralPath,
                ["-Relative"] = ParameterValueKind.Switch,
                ["-RelativeBasePath"] = ParameterValueKind.Path,
                ["-Include"] = ParameterValueKind.PatternList,
                ["-Exclude"] = ParameterValueKind.PatternList
            },
            [AllowedCommandKind.GetContent] = new(StringComparer.OrdinalIgnoreCase)
            {
                ["-Path"] = ParameterValueKind.Path,
                ["-LiteralPath"] = ParameterValueKind.LiteralPath,
                ["-Filter"] = ParameterValueKind.Filter,
                ["-Include"] = ParameterValueKind.PatternList,
                ["-Exclude"] = ParameterValueKind.PatternList,
                ["-ReadCount"] = ParameterValueKind.PositiveInteger,
                ["-TotalCount"] = ParameterValueKind.PositiveInteger,
                ["-Head"] = ParameterValueKind.PositiveInteger,
                ["-Tail"] = ParameterValueKind.PositiveInteger,
                ["-Raw"] = ParameterValueKind.Switch,
                ["-Force"] = ParameterValueKind.Switch,
                ["-Encoding"] = ParameterValueKind.EncodingName,
                ["-Delimiter"] = ParameterValueKind.Delimiter
            },
            [AllowedCommandKind.GetItem] = new(StringComparer.OrdinalIgnoreCase)
            {
                ["-Path"] = ParameterValueKind.Path,
                ["-LiteralPath"] = ParameterValueKind.LiteralPath,
                ["-Filter"] = ParameterValueKind.Filter,
                ["-Include"] = ParameterValueKind.PatternList,
                ["-Exclude"] = ParameterValueKind.PatternList,
                ["-Force"] = ParameterValueKind.Switch
            },
            [AllowedCommandKind.SelectString] = new(StringComparer.OrdinalIgnoreCase)
            {
                ["-Pattern"] = ParameterValueKind.Pattern,
                ["-Path"] = ParameterValueKind.Path,
                ["-LiteralPath"] = ParameterValueKind.LiteralPath,
                ["-Include"] = ParameterValueKind.PatternList,
                ["-Exclude"] = ParameterValueKind.PatternList,
                ["-SimpleMatch"] = ParameterValueKind.Switch,
                ["-CaseSensitive"] = ParameterValueKind.Switch,
                ["-Quiet"] = ParameterValueKind.Switch,
                ["-List"] = ParameterValueKind.Switch,
                ["-NotMatch"] = ParameterValueKind.Switch,
                ["-AllMatches"] = ParameterValueKind.Switch,
                ["-Encoding"] = ParameterValueKind.EncodingName
            },
            [AllowedCommandKind.GetDate] = new(StringComparer.OrdinalIgnoreCase)
            {
                ["-Format"] = ParameterValueKind.Text,
                ["-UFormat"] = ParameterValueKind.Text
            },
            [AllowedCommandKind.GetProcess] = new(StringComparer.OrdinalIgnoreCase)
            {
                ["-Name"] = ParameterValueKind.Text,
                ["-Id"] = ParameterValueKind.PositiveInteger,
                ["-IncludeUserName"] = ParameterValueKind.Switch
            },
            [AllowedCommandKind.GetCommand] = new(StringComparer.OrdinalIgnoreCase)
            {
                ["-Name"] = ParameterValueKind.Text,
                ["-Module"] = ParameterValueKind.Text,
                ["-CommandType"] = ParameterValueKind.Text
            },
            [AllowedCommandKind.GetHelp] = new(StringComparer.OrdinalIgnoreCase)
            {
                ["-Name"] = ParameterValueKind.Text,
                ["-Parameter"] = ParameterValueKind.Text,
                ["-Examples"] = ParameterValueKind.Switch,
                ["-Full"] = ParameterValueKind.Switch
            },
            [AllowedCommandKind.GetFileHash] = new(StringComparer.OrdinalIgnoreCase)
            {
                ["-Path"] = ParameterValueKind.Path,
                ["-LiteralPath"] = ParameterValueKind.LiteralPath,
                ["-Algorithm"] = ParameterValueKind.Algorithm
            },
            [AllowedCommandKind.SelectObject] = new(StringComparer.OrdinalIgnoreCase)
            {
                ["-Property"] = ParameterValueKind.PatternList,
                ["-ExpandProperty"] = ParameterValueKind.Text,
                ["-ExcludeProperty"] = ParameterValueKind.PatternList,
                ["-First"] = ParameterValueKind.PositiveInteger,
                ["-Last"] = ParameterValueKind.PositiveInteger,
                ["-Skip"] = ParameterValueKind.NonNegativeInteger,
                ["-SkipLast"] = ParameterValueKind.NonNegativeInteger,
                ["-Unique"] = ParameterValueKind.Switch
            },
            [AllowedCommandKind.SortObject] = new(StringComparer.OrdinalIgnoreCase)
            {
                ["-Property"] = ParameterValueKind.PatternList,
                ["-Descending"] = ParameterValueKind.Switch,
                ["-Unique"] = ParameterValueKind.Switch,
                ["-CaseSensitive"] = ParameterValueKind.Switch,
                ["-Stable"] = ParameterValueKind.Switch
            },
            [AllowedCommandKind.MeasureObject] = new(StringComparer.OrdinalIgnoreCase)
            {
                ["-Property"] = ParameterValueKind.PatternList,
                ["-Character"] = ParameterValueKind.Switch,
                ["-Word"] = ParameterValueKind.Switch,
                ["-Line"] = ParameterValueKind.Switch,
                ["-IgnoreWhiteSpace"] = ParameterValueKind.Switch,
                ["-Sum"] = ParameterValueKind.Switch,
                ["-Average"] = ParameterValueKind.Switch,
                ["-Maximum"] = ParameterValueKind.Switch,
                ["-Minimum"] = ParameterValueKind.Switch,
                ["-AllStats"] = ParameterValueKind.Switch
            }
        };

    private static readonly HashSet<string> AllowedEncodingNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "ASCII", "BigEndianUnicode", "Byte", "Default", "OEM", "String", "Unicode", "UTF7", "UTF8", "UTF32",
        "utf8BOM", "utf8NoBOM"
    };

    private static readonly HashSet<string> AllowedPathTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "Any", "Container", "Leaf"
    };

    private static readonly HashSet<string> ForbiddenCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "format", "Format-Volume", "Clear-Disk", "Initialize-Disk", "Remove-Partition", "New-Partition", "Set-Partition",
        "diskpart", "bcdedit", "bootrec",
        "shutdown", "Stop-Computer", "Restart-Computer", "logoff",
        "Invoke-Expression", "iex", "Invoke-Command", "icm",
        "Start-Process", "saps", "start", "Start-Job", "sajb",
        "Register-ScheduledTask", "Unregister-ScheduledTask", "schtasks",
        "Set-ExecutionPolicy", "Add-Type", "New-Object",
        "cmd", "cmd.exe", "powershell", "powershell.exe", "pwsh", "pwsh.exe", "bash", "sh",
        "wmic", "wmic.exe", "sc", "sc.exe", "net", "net.exe", "netsh", "netsh.exe",
        "reg", "reg.exe", "regedit", "regsvr32", "regsvr32.exe", "rundll32", "rundll32.exe",
        "mshta", "mshta.exe", "cscript", "cscript.exe", "wscript", "wscript.exe",
        "bitsadmin", "bitsadmin.exe", "certutil", "certutil.exe",
        "Invoke-WebRequest", "iwr", "Invoke-RestMethod", "irm", "curl", "curl.exe", "wget", "wget.exe",
        "Start-BitsTransfer"
    };

    private static readonly HashSet<string> RootProtectedCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "Remove-Item", "ri", "rm", "del", "erase", "rd", "rmdir",
        "Clear-Item", "cli", "Remove-ItemProperty", "rp",
        "Move-Item", "mi", "mv", "move", "Rename-Item", "rni", "ren", "rename"
    };

    private static readonly HashSet<string> PathParameters = new(StringComparer.OrdinalIgnoreCase)
    {
        "-Path", "-LiteralPath", "-RelativeBasePath"
    };

    private static readonly HashSet<string> ForbiddenArgumentTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "-EncodedCommand", "-EncodedArguments", "--encoded-command"
    };

    private static readonly HashSet<string> ExecutableExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".cmd", ".bat", ".com", ".ps1", ".vbs", ".js"
    };

    private const string RiskyCharacters = ";|&><`$(){}@[]\r\n";

    private readonly HashSet<string> _extraAutoApprovedCommands;

    public PowerShellCommandClassifier(
        IEnumerable<string> allowedRootDirectories,
        IEnumerable<string>? extraAutoApprovedCommands = null)
    {
        ArgumentNullException.ThrowIfNull(allowedRootDirectories);
        _allowedRoots = FileSystemTools.NormalizeAllowedRoots(allowedRootDirectories);
        _extraAutoApprovedCommands = extraAutoApprovedCommands is null
            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(
                extraAutoApprovedCommands.Where(command => !string.IsNullOrWhiteSpace(command)).Select(command => command.Trim()),
                StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Splits a command line into the command name and its raw argument tokens (quotes removed).</summary>
    public static (string CommandName, IReadOnlyList<string> Arguments) ParseCommandLine(string command)
    {
        if (string.IsNullOrWhiteSpace(command))
            return (string.Empty, Array.Empty<string>());

        List<string> tokens = Tokenize(command.Trim(), out _);
        return tokens.Count == 0
            ? (string.Empty, Array.Empty<string>())
            : (tokens[0], tokens.Skip(1).ToArray());
    }

    public PowerShellCommandDecision Classify(string command, string workingDirectory)
    {
        if (string.IsNullOrWhiteSpace(command))
            return Deny("Command is empty.", string.Empty, Array.Empty<string>());

        string trimmed = command.Trim();
        List<string> tokens = Tokenize(trimmed, out bool syntaxIssue);
        List<string> operatorFreeTokens = tokens.Where(token => !IsOperatorToken(token)).ToList();
        if (operatorFreeTokens.Count == 0)
            return Deny("Command is empty.", string.Empty, Array.Empty<string>());

        string commandName = operatorFreeTokens[0];
        IReadOnlyList<string> arguments = operatorFreeTokens.Skip(1).ToArray();
        string commandLeaf = GetCommandLeaf(commandName);

        foreach (string token in operatorFreeTokens.Take(1))
        {
            if (IsForbiddenCommandToken(token, commandPosition: true))
                return Deny($"Command '{token}' is forbidden.", commandName, arguments);
        }

        foreach (string token in operatorFreeTokens.Skip(1))
        {
            if (IsForbiddenCommandToken(token, commandPosition: false))
                return Deny($"Command '{token}' is forbidden.", commandName, arguments);
        }

        if (IsForbiddenCommandToken(commandLeaf, commandPosition: true))
            return Deny($"Command '{commandLeaf}' is forbidden.", commandName, arguments);

        bool riskySyntax = syntaxIssue ||
                           trimmed.IndexOfAny(RiskyCharacters.ToCharArray()) >= 0 ||
                           trimmed.Contains("::", StringComparison.Ordinal);

        bool unverifiablePath = false;
        bool targetsAllowedRoot = false;

        // The command itself may be an executable/script path (for example .\script.ps1).
        if (LooksLikePath(commandName))
        {
            PowerShellCommandDecision? commandPathDecision = InspectPath(
                commandName, workingDirectory, commandName, arguments, ref unverifiablePath, ref targetsAllowedRoot);
            if (commandPathDecision is not null)
                return commandPathDecision;
        }

        bool expectPathValue = false;
        foreach (string token in arguments)
        {
            if (IsOperatorToken(token))
            {
                expectPathValue = false;
                continue;
            }

            if (token.StartsWith("-", StringComparison.Ordinal))
            {
                string parameterName = token;
                string? inlineValue = null;
                int colonIndex = token.IndexOf(':');
                if (colonIndex > 0)
                {
                    parameterName = token[..colonIndex];
                    inlineValue = token[(colonIndex + 1)..];
                }

                if (ForbiddenArgumentTokens.Contains(parameterName))
                    return Deny($"Argument '{parameterName}' is forbidden.", commandName, arguments);

                if (PathParameters.Contains(parameterName))
                {
                    if (inlineValue is not null)
                    {
                        expectPathValue = false;
                        PowerShellCommandDecision? decision = InspectPath(
                            inlineValue, workingDirectory, commandName, arguments, ref unverifiablePath, ref targetsAllowedRoot);
                        if (decision is not null)
                            return decision;
                    }
                    else
                    {
                        expectPathValue = true;
                    }
                }
                else
                {
                    expectPathValue = false;
                    if (inlineValue is not null && LooksLikePath(inlineValue))
                    {
                        PowerShellCommandDecision? decision = InspectPath(
                            inlineValue, workingDirectory, commandName, arguments, ref unverifiablePath, ref targetsAllowedRoot);
                        if (decision is not null)
                            return decision;
                    }
                }

                continue;
            }

            bool isPathArgument = expectPathValue || LooksLikePath(token);
            expectPathValue = false;
            if (!isPathArgument)
                continue;

            PowerShellCommandDecision? pathDecision = InspectPath(
                token, workingDirectory, commandName, arguments, ref unverifiablePath, ref targetsAllowedRoot);
            if (pathDecision is not null)
                return pathDecision;
        }

        if (targetsAllowedRoot && RootProtectedCommands.Contains(commandLeaf))
            return Deny("Operations on an allowed root directory are forbidden.", commandName, arguments);

        // Команда из пользовательского списка «без подтверждения» (настройка Agent):
        // запрещённые команды и пути вне разрешённых папок уже отсеяны выше.
        if (!riskySyntax && !unverifiablePath &&
            (_extraAutoApprovedCommands.Contains(commandName) || _extraAutoApprovedCommands.Contains(commandLeaf)))
        {
            return new PowerShellCommandDecision(
                AgentToolPermission.Allow,
                "Command is in the user-configured auto-approved list.",
                commandName,
                arguments);
        }

        if (riskySyntax || unverifiablePath)
        {
            return new PowerShellCommandDecision(
                AgentToolPermission.RequireApproval,
                "Command uses syntax or arguments that require confirmation.",
                commandName,
                arguments);
        }

        if (!AllowedCommandAliases.TryGetValue(commandName, out AllowedCommandKind allowedKind))
        {
            return new PowerShellCommandDecision(
                AgentToolPermission.RequireApproval,
                "Command is not in the allowed list.",
                commandName,
                arguments);
        }

        if (!TryValidateAllowedCommand(allowedKind, arguments, workingDirectory, out string validationReason))
        {
            return new PowerShellCommandDecision(
                AgentToolPermission.RequireApproval,
                validationReason,
                commandName,
                arguments);
        }

        return new PowerShellCommandDecision(
            AgentToolPermission.Allow,
            "Command is in the allowed list.",
            commandName,
            arguments);
    }

    private bool TryValidateAllowedCommand(
        AllowedCommandKind kind,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        out string reason)
    {
        reason = string.Empty;
        if (kind == AllowedCommandKind.Git)
            return TryValidateGitCommand(arguments, out reason);

        Dictionary<string, ParameterValueKind> parameters = CommandParameters[kind];
        var seenParameters = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var positional = new List<string>();
        bool hasPath = false;
        bool hasLiteralPath = false;
        bool hasPattern = false;
        bool hasRecurse = false;
        bool hasDepth = false;

        for (int index = 0; index < arguments.Count; index++)
        {
            string token = arguments[index];
            if (string.IsNullOrEmpty(token))
            {
                reason = "Empty arguments are not allowed for automatic execution.";
                return false;
            }

            if (token.StartsWith("-", StringComparison.Ordinal))
            {
                string parameterName = token;
                string? inlineValue = null;
                int colonIndex = token.IndexOf(':');
                if (colonIndex > 0)
                {
                    parameterName = token[..colonIndex];
                    inlineValue = token[(colonIndex + 1)..];
                }

                if (!parameters.TryGetValue(parameterName, out ParameterValueKind valueKind))
                {
                    reason = $"Parameter '{parameterName}' is not allowed for automatic execution.";
                    return false;
                }

                if (!seenParameters.Add(parameterName))
                {
                    reason = $"Duplicate parameter '{parameterName}' requires confirmation.";
                    return false;
                }

                if (valueKind == ParameterValueKind.Switch)
                {
                    if (inlineValue is not null)
                    {
                        reason = $"Switch '{parameterName}' does not accept a value.";
                        return false;
                    }

                    if (string.Equals(parameterName, "-Recurse", StringComparison.OrdinalIgnoreCase))
                        hasRecurse = true;
                    continue;
                }

                string value;
                if (inlineValue is not null)
                {
                    value = inlineValue;
                }
                else
                {
                    if (index + 1 >= arguments.Count || LooksLikeParameter(arguments[index + 1]))
                    {
                        reason = $"Parameter '{parameterName}' requires a value.";
                        return false;
                    }

                    value = arguments[++index];
                }

                if (string.IsNullOrEmpty(value))
                {
                    reason = $"Parameter '{parameterName}' has an empty value.";
                    return false;
                }

                if (!TryValidateParameterValue(valueKind, parameterName, value, workingDirectory, out reason))
                    return false;

                if (valueKind == ParameterValueKind.Path &&
                    string.Equals(parameterName, "-Path", StringComparison.OrdinalIgnoreCase))
                {
                    hasPath = true;
                }
                else if (valueKind == ParameterValueKind.LiteralPath)
                {
                    hasLiteralPath = true;
                }

                if (string.Equals(parameterName, "-Pattern", StringComparison.OrdinalIgnoreCase))
                    hasPattern = true;
                if (string.Equals(parameterName, "-Depth", StringComparison.OrdinalIgnoreCase))
                    hasDepth = true;

                continue;
            }

            positional.Add(token);
        }

        if (hasPath && hasLiteralPath)
        {
            reason = "Using both -Path and -LiteralPath requires confirmation.";
            return false;
        }

        switch (kind)
        {
            case AllowedCommandKind.GetLocation:
                if (positional.Count > 0)
                {
                    reason = "Get-Location arguments require confirmation.";
                    return false;
                }
                break;

            case AllowedCommandKind.SelectString:
                if (positional.Count > 0)
                {
                    reason = "Select-String requires named -Pattern and -Path/-LiteralPath for automatic execution.";
                    return false;
                }
                if (!hasPattern)
                {
                    reason = "Select-String requires -Pattern for automatic execution.";
                    return false;
                }
                if (!hasPath && !hasLiteralPath)
                {
                    reason = "Select-String requires -Path or -LiteralPath for automatic execution.";
                    return false;
                }
                break;

            case AllowedCommandKind.GetDate:
            case AllowedCommandKind.GetCommand:
            case AllowedCommandKind.GetHelp:
            case AllowedCommandKind.MeasureObject:
            case AllowedCommandKind.SelectObject:
            case AllowedCommandKind.SortObject:
            case AllowedCommandKind.GetProcess:
                if (positional.Count > 8 || positional.Any(value => !IsSafeTextValue(value)))
                {
                    reason = "Positional arguments for this command are not allowed for automatic execution.";
                    return false;
                }
                break;

            case AllowedCommandKind.GetFileHash:
                if (positional.Count > 1)
                {
                    reason = "Multiple positional path arguments require confirmation.";
                    return false;
                }
                if (positional.Count == 1)
                {
                    if (hasPath || hasLiteralPath)
                    {
                        reason = "Positional path conflicts with -Path/-LiteralPath.";
                        return false;
                    }
                    if (!TryValidatePathValue(positional[0], workingDirectory, out reason))
                        return false;
                }
                break;

            case AllowedCommandKind.GetChildItem:
            case AllowedCommandKind.TestPath:
            case AllowedCommandKind.ResolvePath:
            case AllowedCommandKind.GetContent:
            case AllowedCommandKind.GetItem:
                if (positional.Count > 1)
                {
                    reason = "Multiple positional path arguments require confirmation.";
                    return false;
                }

                if (positional.Count == 1)
                {
                    if (hasPath || hasLiteralPath)
                    {
                        reason = "Positional path conflicts with -Path/-LiteralPath.";
                        return false;
                    }

                    if (string.Equals(positional[0], "-", StringComparison.Ordinal) ||
                        !TryValidatePathValue(positional[0], workingDirectory, out reason))
                    {
                        return false;
                    }
                }
                break;
        }

        if (kind == AllowedCommandKind.GetChildItem && hasDepth && !hasRecurse)
        {
            reason = "-Depth is allowed automatically only together with -Recurse.";
            return false;
        }

        return true;
    }

    private bool TryValidateParameterValue(
        ParameterValueKind valueKind,
        string parameterName,
        string value,
        string workingDirectory,
        out string reason)
    {
        reason = string.Empty;
        switch (valueKind)
        {
            case ParameterValueKind.Path:
            case ParameterValueKind.LiteralPath:
                if (value.Contains(',', StringComparison.Ordinal))
                {
                    reason = $"Parameter '{parameterName}' contains ambiguous comma-separated values.";
                    return false;
                }
                return TryValidatePathValue(value, workingDirectory, out reason);

            case ParameterValueKind.Filter:
                if (!IsSafeFilterValue(value))
                {
                    reason = $"Filter value '{value}' is not allowed for automatic execution.";
                    return false;
                }
                return true;

            case ParameterValueKind.PatternList:
                if (!IsSafePatternList(value))
                {
                    reason = $"Pattern list '{value}' is not allowed for automatic execution.";
                    return false;
                }
                return true;

            case ParameterValueKind.Pattern:
                if (!IsSafeSelectStringPattern(value))
                {
                    reason = $"Pattern '{value}' is not allowed for automatic execution.";
                    return false;
                }
                return true;

            case ParameterValueKind.PositiveInteger:
                if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int positive) ||
                    positive <= 0 || positive > 1_000_000)
                {
                    reason = $"Parameter '{parameterName}' requires a positive integer.";
                    return false;
                }
                return true;

            case ParameterValueKind.NonNegativeInteger:
                if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int nonNegative) ||
                    nonNegative < 0 || nonNegative > 1_000)
                {
                    reason = $"Parameter '{parameterName}' requires a non-negative integer up to 1000.";
                    return false;
                }
                return true;

            case ParameterValueKind.EncodingName:
                if (!AllowedEncodingNames.Contains(value))
                {
                    reason = $"Encoding '{value}' is not allowed for automatic execution.";
                    return false;
                }
                return true;

            case ParameterValueKind.PathType:
                if (!AllowedPathTypes.Contains(value))
                {
                    reason = $"PathType '{value}' is not allowed for automatic execution.";
                    return false;
                }
                return true;

            case ParameterValueKind.Delimiter:
                if (value.Length == 0 || value.Length > 16 || value.Any(char.IsControl))
                {
                    reason = $"Delimiter '{value}' is not allowed for automatic execution.";
                    return false;
                }
                return true;

            case ParameterValueKind.Text:
                if (!IsSafeTextValue(value))
                {
                    reason = $"Value '{value}' for '{parameterName}' is not allowed for automatic execution.";
                    return false;
                }
                return true;

            case ParameterValueKind.Algorithm:
                if (!AllowedHashAlgorithms.Contains(value))
                {
                    reason = $"Algorithm '{value}' is not allowed for automatic execution.";
                    return false;
                }
                return true;

            default:
                reason = $"Parameter '{parameterName}' is not allowed for automatic execution.";
                return false;
        }
    }

    private bool TryValidatePathValue(string value, string workingDirectory, out string reason)
    {
        reason = string.Empty;
        if (string.IsNullOrWhiteSpace(value) ||
            value.Contains(',', StringComparison.Ordinal) ||
            IsDynamicPathToken(value))
        {
            reason = $"Path argument '{value}' is not verifiable inside allowed directories.";
            return false;
        }

        if (!TryResolvePathArgument(value, workingDirectory, out _, out bool outside))
        {
            reason = outside
                ? $"Path argument '{value}' is outside the allowed directories."
                : $"Path argument '{value}' is not valid.";
            return false;
        }

        return true;
    }

    private bool TryValidateGitCommand(IReadOnlyList<string> arguments, out string reason)
    {
        reason = string.Empty;
        string? subcommand = null;
        bool afterSubcommand = false;
        foreach (string token in arguments)
        {
            if (token.StartsWith("-", StringComparison.Ordinal))
            {
                if (token.Length > 128 ||
                    !token.Skip(1).All(character => char.IsLetterOrDigit(character) || character is '-' or '_' or '=' or '.'))
                {
                    reason = $"Git parameter '{token}' is not allowed for automatic execution.";
                    return false;
                }
                continue;
            }

            if (!afterSubcommand)
            {
                subcommand = token;
                afterSubcommand = true;
                if (!AllowedGitSubcommands.Contains(token))
                {
                    reason = $"Git command '{token}' requires confirmation.";
                    return false;
                }
                continue;
            }

            if (!IsSafeTextValue(token))
            {
                reason = $"Git argument '{token}' is not allowed for automatic execution.";
                return false;
            }
        }

        if (subcommand is null)
        {
            reason = "Git requires a read-only subcommand (status, log, diff, show, ...).";
            return false;
        }

        return true;
    }

    private static bool IsSafeTextValue(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 256)
            return false;

        foreach (char character in value)
        {
            if (char.IsControl(character))
                return false;
            if (character is ';' or '|' or '&' or '>' or '<' or '$' or '`' or '(' or ')' or '{' or '}' or '@' or '[' or ']' or '"' or '\'')
                return false;
        }

        return true;
    }

    private static bool IsSafeFilterValue(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 256)
            return false;

        foreach (char character in value)
        {
            if (char.IsLetterOrDigit(character) ||
                character is ' ' or '.' or '_' or '-' or '*' or '?' or ',')
            {
                continue;
            }

            return false;
        }

        return true;
    }

    private static bool IsSafePatternList(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return false;

        string[] parts = value.Split(',');
        return parts.Length <= 16 && parts.All(part => IsSafeFilterValue(part.Trim()));
    }

    private static bool IsSafeSelectStringPattern(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 512)
            return false;

        foreach (char character in value)
        {
            if (character is '/' or '\\' or ':' or '\r' or '\n' or '\t' or '"' or '\'' or
                '|' or '&' or ';' or '>' or '<' or '$' or '`' or '(' or ')' or '{' or '}' or '@' or '[' or ']')
            {
                return false;
            }

            if (char.IsControl(character))
                return false;
        }

        return true;
    }

    private static bool LooksLikeParameter(string token) =>
        token.Length > 1 && token.StartsWith("-", StringComparison.Ordinal);

    private PowerShellCommandDecision? InspectPath(
        string pathToken,
        string workingDirectory,
        string commandName,
        IReadOnlyList<string> arguments,
        ref bool unverifiablePath,
        ref bool targetsAllowedRoot)
    {
        if (IsDynamicPathToken(pathToken))
        {
            return Deny(
                $"Path argument '{pathToken}' uses dynamic expressions and cannot be verified inside allowed directories.",
                commandName,
                arguments);
        }

        if (!TryResolvePathArgument(pathToken, workingDirectory, out string fullPath, out bool outside))
        {
            if (outside)
            {
                return Deny(
                    $"Path argument '{pathToken}' is outside the allowed directories.",
                    commandName,
                    arguments);
            }

            unverifiablePath = true;
            return null;
        }

        if (_allowedRoots.Any(root => PathsEqual(root, fullPath)))
            targetsAllowedRoot = true;

        return null;
    }

    private bool TryResolvePathArgument(
        string token,
        string workingDirectory,
        out string fullPath,
        out bool outside)
    {
        fullPath = string.Empty;
        outside = false;

        string input = token.Trim();
        if (input.Length == 0)
            return false;

        if (input.StartsWith("~", StringComparison.Ordinal))
        {
            outside = true;
            return false;
        }

        // Drive-relative paths like "C:folder" are ambiguous; refuse them.
        if (input.Length >= 2 && input[1] == ':' &&
            !(input.Length >= 3 && (input[2] == '\\' || input[2] == '/')))
        {
            outside = true;
            return false;
        }

        try
        {
            string candidate = Path.GetFullPath(
                Path.IsPathRooted(input) ? input : Path.Combine(workingDirectory, input));

            if (!PowerShellSession.IsSameOrDescendantOfAny(_allowedRoots, candidate))
            {
                outside = true;
                return false;
            }

            fullPath = candidate;
            return true;
        }
        catch (Exception ex) when (
            ex is ArgumentException or NotSupportedException or PathTooLongException or System.Security.SecurityException)
        {
            return false;
        }
    }

    private static bool IsDynamicPathToken(string token)
    {
        return token.Contains('$', StringComparison.Ordinal) ||
               token.Contains('`', StringComparison.Ordinal);
    }

    private static bool LooksLikePath(string token)
    {
        if (string.IsNullOrWhiteSpace(token))
            return false;

        if (token is "." or "..")
            return true;

        if (token.StartsWith(".", StringComparison.Ordinal) ||
            token.StartsWith("~", StringComparison.Ordinal))
        {
            return token.StartsWith(".\\", StringComparison.Ordinal) ||
                   token.StartsWith("./", StringComparison.Ordinal) ||
                   token.StartsWith("..\\", StringComparison.Ordinal) ||
                   token.StartsWith("../", StringComparison.Ordinal) ||
                   token is "." or ".." ||
                   token.StartsWith("~", StringComparison.Ordinal);
        }

        return token.IndexOfAny(new[] { '/', '\\', ':', '*', '?' }) >= 0 ||
               Path.IsPathRooted(token);
    }

    private static string GetCommandLeaf(string commandName)
    {
        if (string.IsNullOrWhiteSpace(commandName))
            return string.Empty;

        string leaf = commandName;
        int slash = leaf.LastIndexOfAny(new[] { '\\', '/' });
        if (slash >= 0 && slash < leaf.Length - 1)
            leaf = leaf[(slash + 1)..];

        return leaf;
    }

    private static bool IsForbiddenCommandToken(string token, bool commandPosition = false)
    {
        if (string.IsNullOrWhiteSpace(token))
            return false;

        string leaf = GetCommandLeaf(token);
        if (ForbiddenCommands.Contains(token) || ForbiddenCommands.Contains(leaf))
            return true;

        string extension = Path.GetExtension(leaf);
        if ((commandPosition || ExecutableExtensions.Contains(extension)) &&
            ForbiddenCommands.Contains(Path.GetFileNameWithoutExtension(leaf)))
        {
            return true;
        }

        return false;
    }

    private static bool IsOperatorToken(string token) =>
        token is ";" or "|" or "&" or "(" or ")" or "{" or "}";

    private static PowerShellCommandDecision Deny(
        string reason,
        string commandName,
        IReadOnlyList<string> arguments) =>
        new(AgentToolPermission.Deny, reason, commandName, arguments);

    private static List<string> Tokenize(string command, out bool syntaxIssue)
    {
        var tokens = new List<string>();
        var current = new StringBuilder();
        char quote = '\0';
        syntaxIssue = false;
        bool hasToken = false;

        void FlushToken()
        {
            if (hasToken || current.Length > 0)
            {
                tokens.Add(current.ToString());
                current.Clear();
                hasToken = false;
            }
        }

        foreach (char character in command)
        {
            if (quote != '\0')
            {
                if (character == quote)
                {
                    quote = '\0';
                    continue;
                }

                current.Append(character);
                hasToken = true;
                continue;
            }

            if (character is '\'' or '"')
            {
                quote = character;
                hasToken = true;
                continue;
            }

            if (char.IsWhiteSpace(character))
            {
                FlushToken();
                continue;
            }

            if (IsOperatorToken(character.ToString()))
            {
                FlushToken();
                tokens.Add(character.ToString());
                continue;
            }

            current.Append(character);
            hasToken = true;
        }

        if (quote != '\0')
            syntaxIssue = true;

        FlushToken();
        return tokens;
    }

    private static bool PathsEqual(string left, string right)
    {
        StringComparison comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        return string.Equals(
            Path.TrimEndingDirectorySeparator(left),
            Path.TrimEndingDirectorySeparator(right),
            comparison);
    }
}

/// <summary>Shared PowerShell working-directory state and process runner.</summary>
public sealed class PowerShellSession
{
    private static readonly JsonSerializerOptions OutputJsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly object _sync = new();
    private readonly IReadOnlyList<string> _allowedRoots;
    private readonly PowerShellCommandClassifier _classifier;
    private string _currentDirectory;

    public PowerShellSession(PowerShellToolOptions options, Guid? conversationId = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        Options = options;
        ConversationId = conversationId;
        _allowedRoots = options.AllowedRootDirectories;
        if (_allowedRoots.Count == 0)
            throw new ArgumentException("At least one allowed root directory is required.", nameof(options));
        _classifier = new PowerShellCommandClassifier(_allowedRoots, options.ExtraAutoApprovedCommands);
        _currentDirectory = _allowedRoots[0];
    }

    public PowerShellToolOptions Options { get; }
    public Guid? ConversationId { get; }
    public IReadOnlyList<string> AllowedRootDirectories => _allowedRoots;

    public string GetWorkingDirectory()
    {
        lock (_sync)
            return _currentDirectory;
    }

    public bool TryResolveWorkingDirectory(string? requestedPath, out string fullPath, out string error)
    {
        fullPath = string.Empty;
        error = string.Empty;

        try
        {
            string current;
            lock (_sync)
                current = _currentDirectory;

            string input = requestedPath?.Trim() ?? string.Empty;
            if (input.Length == 0)
            {
                fullPath = current;
                return true;
            }

            if (input.StartsWith("~", StringComparison.Ordinal) ||
                input.IndexOfAny(new[] { '$', '`', ';', '|', '&', '>', '<', '\r', '\n' }) >= 0)
            {
                error = "Working directory must be a plain path inside the allowed directories.";
                return false;
            }

            string candidate = Path.TrimEndingDirectorySeparator(Path.GetFullPath(
                Path.IsPathRooted(input) ? input : Path.Combine(current, input)));

            if (!IsSameOrDescendantOfAny(_allowedRoots, candidate))
            {
                error = "Working directory is outside the allowed directories.";
                return false;
            }

            if (!Directory.Exists(candidate))
            {
                error = "Working directory does not exist.";
                return false;
            }

            if (!EnsureNoReparsePoints(candidate))
            {
                error = "Working directory contains a symbolic link or reparse point.";
                return false;
            }

            fullPath = candidate;
            return true;
        }
        catch (Exception ex) when (
            ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException or System.Security.SecurityException)
        {
            error = $"Invalid working directory path: {ex.Message}";
            return false;
        }
    }

    public bool TrySetWorkingDirectory(string requestedPath, out string fullPath, out string error)
    {
        fullPath = string.Empty;
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(requestedPath))
        {
            error = "A non-empty path is required.";
            return false;
        }

        if (!TryResolveWorkingDirectory(requestedPath, out fullPath, out error))
            return false;

        lock (_sync)
            _currentDirectory = fullPath;

        return true;
    }

    public AgentToolPermission ClassifyCommand(string command, string workingDirectory) =>
        _classifier.Classify(command, workingDirectory).Permission;

    public async Task<string> ExecuteCommandAsync(
        string command,
        string? requestedWorkingDirectory,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(command);
        cancellationToken.ThrowIfCancellationRequested();

        string effectiveWorkingDirectory;
        if (string.IsNullOrWhiteSpace(requestedWorkingDirectory))
        {
            effectiveWorkingDirectory = GetWorkingDirectory();
        }
        else if (!TryResolveWorkingDirectory(requestedWorkingDirectory, out effectiveWorkingDirectory, out string workingDirectoryError))
        {
            throw new ArgumentException(workingDirectoryError, nameof(requestedWorkingDirectory));
        }

        PowerShellCommandDecision decision = _classifier.Classify(command, effectiveWorkingDirectory);
        if (decision.Permission == AgentToolPermission.Deny)
            throw new UnauthorizedAccessException(decision.Reason);

        PowerShellExecutionResult result = await RunProcessAsync(
            command,
            effectiveWorkingDirectory,
            cancellationToken).ConfigureAwait(false);

        return JsonSerializer.Serialize(new
        {
            workingDirectory = effectiveWorkingDirectory,
            exitCode = result.ExitCode,
            timedOut = result.TimedOut,
            stdout = result.StdoutTruncated ? result.Stdout + "\n...[truncated]" : result.Stdout,
            stderr = result.StderrTruncated ? result.Stderr + "\n...[truncated]" : result.Stderr,
            stdoutTruncated = result.StdoutTruncated,
            stderrTruncated = result.StderrTruncated
        }, OutputJsonOptions);
    }

    private async Task<PowerShellExecutionResult> RunProcessAsync(
        string command,
        string workingDirectory,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var startInfo = new ProcessStartInfo
        {
            FileName = ResolvePowerShellExecutable(),
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            StandardErrorEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)
        };

        startInfo.ArgumentList.Add("-NoLogo");
        startInfo.ArgumentList.Add("-NoProfile");
        startInfo.ArgumentList.Add("-NonInteractive");
        startInfo.ArgumentList.Add("-ExecutionPolicy");
        startInfo.ArgumentList.Add("Bypass");

        string script =
            "$ProgressPreference = 'SilentlyContinue'; " +
            "[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false); " +
            "$OutputEncoding = [Console]::OutputEncoding;\n" + command;
        startInfo.ArgumentList.Add("-EncodedCommand");
        startInfo.ArgumentList.Add(Convert.ToBase64String(Encoding.Unicode.GetBytes(script)));

        using var process = new Process { StartInfo = startInfo };
        if (!process.Start())
            throw new InvalidOperationException("Failed to start PowerShell process.");

        try
        {
            process.StandardInput.Close();
        }
        catch (IOException)
        {
        }

        Task<CapturedOutput> stdoutTask = ReadLimitedAsync(process.StandardOutput, Options.MaxOutputCharacters);
        Task<CapturedOutput> stderrTask = ReadLimitedAsync(process.StandardError, Options.MaxOutputCharacters);

        bool timedOut = false;
        using var waitCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        waitCancellation.CancelAfter(Options.CommandTimeout);
        try
        {
            await process.WaitForExitAsync(waitCancellation.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            timedOut = !cancellationToken.IsCancellationRequested;
            KillProcessTree(process);
            try
            {
                await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (InvalidOperationException)
            {
            }

            if (cancellationToken.IsCancellationRequested)
            {
                await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);
                throw;
            }
        }

        CapturedOutput stdout = await stdoutTask.ConfigureAwait(false);
        CapturedOutput stderr = await stderrTask.ConfigureAwait(false);

        int? exitCode = null;
        try
        {
            if (process.HasExited)
                exitCode = process.ExitCode;
        }
        catch (InvalidOperationException)
        {
        }

        return new PowerShellExecutionResult(
            exitCode,
            timedOut,
            stdout.Text,
            stderr.Text,
            stdout.Truncated,
            stderr.Truncated);
    }

    private string ResolvePowerShellExecutable()
    {
        if (!string.IsNullOrWhiteSpace(Options.PowerShellExecutablePath))
            return Options.PowerShellExecutablePath!;

        string systemRoot = Environment.GetEnvironmentVariable("SystemRoot") ?? string.Empty;
        if (systemRoot.Length > 0)
        {
            string windowsPowerShell = Path.Combine(
                systemRoot,
                "System32",
                "WindowsPowerShell",
                "v1.0",
                "powershell.exe");
            if (File.Exists(windowsPowerShell))
                return windowsPowerShell;
        }

        return OperatingSystem.IsWindows() ? "powershell.exe" : "pwsh";
    }

    private static async Task<CapturedOutput> ReadLimitedAsync(StreamReader reader, int maxCharacters)
    {
        var builder = new StringBuilder();
        bool truncated = false;
        char[] buffer = new char[2048];

        while (true)
        {
            int read = await reader.ReadAsync(buffer.AsMemory(0, buffer.Length)).ConfigureAwait(false);
            if (read == 0)
                break;

            if (builder.Length < maxCharacters)
            {
                int take = Math.Min(read, maxCharacters - builder.Length);
                builder.Append(buffer, 0, take);
                if (take < read)
                    truncated = true;
            }
            else
            {
                truncated = true;
            }
        }

        return new CapturedOutput(builder.ToString(), truncated);
    }

    private static void KillProcessTree(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
        }
        catch (System.ComponentModel.Win32Exception)
        {
        }
    }

    internal static bool IsSameOrDescendantOfAny(IReadOnlyList<string> roots, string fullPath)
    {
        foreach (string root in roots)
        {
            if (IsSameOrDescendant(root, fullPath))
                return true;
        }

        return false;
    }

    private static bool IsSameOrDescendant(string ancestor, string path)
    {
        StringComparison comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        string normalizedRoot = Path.TrimEndingDirectorySeparator(ancestor);
        string normalizedPath = Path.TrimEndingDirectorySeparator(path);
        if (string.Equals(normalizedPath, normalizedRoot, comparison))
            return true;

        string rootWithSeparator = Path.EndsInDirectorySeparator(normalizedRoot)
            ? normalizedRoot
            : normalizedRoot + Path.DirectorySeparatorChar;
        return normalizedPath.StartsWith(rootWithSeparator, comparison);
    }

    private static bool EnsureNoReparsePoints(string fullPath)
    {
        string? volumeRoot = Path.GetPathRoot(fullPath);
        if (string.IsNullOrEmpty(volumeRoot))
            return false;

        try
        {
            CheckComponent(volumeRoot);
            string relative = Path.GetRelativePath(volumeRoot, fullPath);
            string[] components = relative.Split(
                new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
                StringSplitOptions.RemoveEmptyEntries);
            string current = volumeRoot;
            for (int i = 0; i < components.Length; i++)
            {
                current = Path.Combine(current, components[i]);
                CheckComponent(current);
                FileAttributes attributes = File.GetAttributes(current);
                if (i < components.Length - 1 && (attributes & FileAttributes.Directory) == 0)
                    return false;
            }

            return true;
        }
        catch (Exception ex) when (
            ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            return false;
        }

        static void CheckComponent(string componentPath)
        {
            FileAttributes attributes = File.GetAttributes(componentPath);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Reparse point is not allowed.");

            FileSystemInfo info = (attributes & FileAttributes.Directory) != 0
                ? new DirectoryInfo(componentPath)
                : new FileInfo(componentPath);
            if (info.LinkTarget is not null)
                throw new IOException("Symbolic link is not allowed.");
        }
    }

    private sealed record CapturedOutput(string Text, bool Truncated);

    private sealed record PowerShellExecutionResult(
        int? ExitCode,
        bool TimedOut,
        string Stdout,
        string Stderr,
        bool StdoutTruncated,
        bool StderrTruncated);
}

/// <summary>Factories for the base PowerShell tools.</summary>
public static class PowerShellTools
{
    public const string RunCommandToolName = "RunPowerShell";
    public const string GetWorkingDirectoryToolName = "GetPowerShellWorkingDirectory";
    public const string SetWorkingDirectoryToolName = "SetPowerShellWorkingDirectory";

    public static IReadOnlyList<IAgentTool> CreateTools(PowerShellSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        return Array.AsReadOnly<IAgentTool>(
        [
            new RunPowerShellTool(session),
            new GetPowerShellWorkingDirectoryTool(session),
            new SetPowerShellWorkingDirectoryTool(session)
        ]);
    }

    public static bool IsPowerShellToolName(string? toolName) =>
        string.Equals(toolName, RunCommandToolName, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(toolName, GetWorkingDirectoryToolName, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(toolName, SetWorkingDirectoryToolName, StringComparison.OrdinalIgnoreCase);

    internal static bool TryParseRunArguments(
        string argumentsJson,
        out string? command,
        out string? workingDirectory)
    {
        command = null;
        workingDirectory = null;

        try
        {
            using JsonDocument document = JsonDocument.Parse(argumentsJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return false;

            if (!document.RootElement.TryGetProperty("command", out JsonElement commandElement) ||
                commandElement.ValueKind != JsonValueKind.String)
            {
                return false;
            }

            command = commandElement.GetString();
            if (string.IsNullOrWhiteSpace(command))
                return false;

            if (document.RootElement.TryGetProperty("working_directory", out JsonElement workingDirectoryElement) &&
                workingDirectoryElement.ValueKind != JsonValueKind.Null)
            {
                if (workingDirectoryElement.ValueKind != JsonValueKind.String)
                    return false;
                workingDirectory = workingDirectoryElement.GetString();
            }

            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private sealed class RunPowerShellTool(PowerShellSession session) : IAgentTool
    {
        private const string Schema = """
            {"type":"object","properties":{"command":{"type":"string","description":"PowerShell command to execute, for example Get-ChildItem -Path ."},"working_directory":{"type":"string","description":"Optional working directory inside an allowed root. Defaults to the current PowerShell working directory."}},"required":["command"],"additionalProperties":false}
            """;

        public AgentToolDefinition Definition { get; } = new(
            RunCommandToolName,
            "Executes a PowerShell command in an allowed working directory. Simple read-only commands from the allowed list run automatically; other commands require user approval; forbidden commands and paths outside allowed directories are denied. Output size and execution time are limited.",
            Schema);

        public async Task<string> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ToolArguments.RequireObject(arguments);

            string command = ToolArguments.RequiredString(arguments, "command");
            string? workingDirectory = ToolArguments.OptionalString(arguments, "working_directory");
            return await session.ExecuteCommandAsync(command, workingDirectory, cancellationToken).ConfigureAwait(false);
        }
    }

    private sealed class GetPowerShellWorkingDirectoryTool(PowerShellSession session) : IAgentTool
    {
        private const string Schema = """
            {"type":"object","properties":{},"additionalProperties":false}
            """;

        public AgentToolDefinition Definition { get; } = new(
            GetWorkingDirectoryToolName,
            "Returns the current PowerShell working directory used by RunPowerShell. It is always inside an allowed directory.",
            Schema);

        public Task<string> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ToolArguments.RequireObject(arguments);

            string result = JsonSerializer.Serialize(new
            {
                workingDirectory = session.GetWorkingDirectory()
            }, new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });

            return Task.FromResult(result);
        }
    }

    private sealed class SetPowerShellWorkingDirectoryTool(PowerShellSession session) : IAgentTool
    {
        private const string Schema = """
            {"type":"object","properties":{"path":{"type":"string","description":"Directory path inside an allowed root, absolute or relative to the current PowerShell working directory."}},"required":["path"],"additionalProperties":false}
            """;

        public AgentToolDefinition Definition { get; } = new(
            SetWorkingDirectoryToolName,
            "Changes the current PowerShell working directory for subsequent RunPowerShell calls. The directory must exist inside an allowed directory and must not be a symbolic link or reparse point.",
            Schema);

        public Task<string> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ToolArguments.RequireObject(arguments);

            string path = ToolArguments.RequiredString(arguments, "path");
            if (!session.TrySetWorkingDirectory(path, out string fullPath, out string error))
                throw new ArgumentException(error, nameof(arguments));

            string result = JsonSerializer.Serialize(new
            {
                workingDirectory = fullPath,
                changed = true
            }, new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });

            return Task.FromResult(result);
        }
    }

    private static class ToolArguments
    {
        public static void RequireObject(JsonElement arguments)
        {
            if (arguments.ValueKind != JsonValueKind.Object)
                throw new ArgumentException("Tool arguments must be a JSON object.", nameof(arguments));
        }

        public static string RequiredString(JsonElement arguments, string propertyName)
        {
            if (!arguments.TryGetProperty(propertyName, out JsonElement value) ||
                value.ValueKind != JsonValueKind.String)
            {
                throw new ArgumentException($"Missing string argument '{propertyName}'.", nameof(arguments));
            }

            string? result = value.GetString();
            if (string.IsNullOrWhiteSpace(result))
                throw new ArgumentException($"Argument '{propertyName}' cannot be empty.", nameof(arguments));

            return result;
        }

        public static string? OptionalString(JsonElement arguments, string propertyName)
        {
            if (!arguments.TryGetProperty(propertyName, out JsonElement value) ||
                value.ValueKind == JsonValueKind.Null)
            {
                return null;
            }

            if (value.ValueKind != JsonValueKind.String)
                throw new ArgumentException($"Argument '{propertyName}' must be a string.", nameof(arguments));

            return value.GetString();
        }
    }
}

/// <summary>
/// Combines existing per-tool permissions with call-level checks for PowerShell commands:
/// allowed commands execute automatically, non-whitelisted commands require approval,
/// forbidden commands are denied before any approval question.
/// </summary>
public sealed class PowerShellAgentPermissionPolicy : IAgentPermissionPolicy, IAgentToolCallPermissionPolicy
{
    private readonly IAgentPermissionPolicy _basePolicy;
    private readonly PowerShellSession _session;

    public PowerShellAgentPermissionPolicy(
        IAgentPermissionPolicy basePolicy,
        PowerShellSession session)
    {
        _basePolicy = basePolicy ?? throw new ArgumentNullException(nameof(basePolicy));
        _session = session ?? throw new ArgumentNullException(nameof(session));
    }

    public AgentToolPermission GetPermission(string toolName)
    {
        if (PowerShellTools.IsPowerShellToolName(toolName))
            return AgentToolPermission.Allow;

        return _basePolicy.GetPermission(toolName);
    }

    public AgentToolPermission GetPermission(AgentToolDefinition tool, AgentToolCall call)
    {
        ArgumentNullException.ThrowIfNull(tool);
        ArgumentNullException.ThrowIfNull(call);

        if (!string.Equals(tool.Name, PowerShellTools.RunCommandToolName, StringComparison.OrdinalIgnoreCase))
            return AgentToolPermission.Allow;

        if (!PowerShellTools.TryParseRunArguments(call.ArgumentsJson, out string? command, out string? workingDirectory) ||
            string.IsNullOrWhiteSpace(command))
        {
            return AgentToolPermission.Deny;
        }

        if (!_session.TryResolveWorkingDirectory(workingDirectory, out string resolvedWorkingDirectory, out _))
            return AgentToolPermission.Deny;

        return _session.ClassifyCommand(command, resolvedWorkingDirectory);
    }
}
