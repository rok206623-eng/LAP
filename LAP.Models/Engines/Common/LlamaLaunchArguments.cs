using System.Text;

namespace LAP.Models.Engines.Common;

/// <summary>
/// Parses user-entered llama.cpp launch arguments and validates that they do not conflict
/// with options managed directly by LAP (<see cref="EngineLaunchOptions"/>).
/// </summary>
public static class LlamaLaunchArguments
{
    private static readonly HashSet<string> LapManagedOptions = new(StringComparer.OrdinalIgnoreCase)
    {
        "-m", "--model",
        "-c", "--ctx-size",
        "-ngl", "--gpu-layers", "--n-gpu-layers",
        "--host",
        "--port"
    };

    /// <summary>
    /// Splits a multiline argument string into individual arguments. Whitespace separates arguments;
    /// single and double quotes group values containing spaces. Inside double quotes Windows-style
    /// backslash rules apply only before a double quote, so paths and regexes keep their backslashes.
    /// </summary>
    public static bool TryParse(
        string? text,
        out IReadOnlyList<string> arguments,
        out string? error)
    {
        var result = new List<string>();
        arguments = Array.Empty<string>();
        error = null;

        if (string.IsNullOrEmpty(text))
        {
            arguments = Array.Empty<string>();
            return true;
        }

        var current = new StringBuilder();
        bool tokenStarted = false;
        char quote = '\0';
        int index = 0;

        while (index < text.Length)
        {
            char character = text[index];

            if (quote == '\'')
            {
                if (character == '\'')
                {
                    quote = '\0';
                    index++;
                    continue;
                }

                if (character == '\0')
                {
                    error = "Дополнительные аргументы не должны содержать NUL-символ.";
                    return false;
                }

                current.Append(character);
                tokenStarted = true;
                index++;
                continue;
            }

            if (quote == '"')
            {
                if (character == '"')
                {
                    quote = '\0';
                    index++;
                    continue;
                }

                if (character == '\\')
                {
                    int backslashCount = 0;
                    while (index < text.Length && text[index] == '\\')
                    {
                        backslashCount++;
                        index++;
                    }

                    if (index < text.Length && text[index] == '"')
                    {
                        current.Append('\\', backslashCount / 2);
                        if (backslashCount % 2 == 1)
                        {
                            current.Append('"');
                            index++;
                        }
                        else
                        {
                            quote = '\0';
                            index++;
                        }
                    }
                    else
                    {
                        current.Append('\\', backslashCount);
                    }

                    tokenStarted = true;
                    continue;
                }

                if (character == '\0')
                {
                    error = "Дополнительные аргументы не должны содержать NUL-символ.";
                    return false;
                }

                current.Append(character);
                tokenStarted = true;
                index++;
                continue;
            }

            if (char.IsWhiteSpace(character))
            {
                if (tokenStarted)
                {
                    result.Add(current.ToString());
                    current.Clear();
                    tokenStarted = false;
                }

                index++;
                continue;
            }

            if (character is '"' or '\'')
            {
                quote = character;
                tokenStarted = true;
                index++;
                continue;
            }

            if (character == '\0')
            {
                error = "Дополнительные аргументы не должны содержать NUL-символ.";
                return false;
            }

            current.Append(character);
            tokenStarted = true;
            index++;
        }

        if (quote != '\0')
        {
            error = "Незакрытая кавычка в дополнительных аргументах запуска.";
            return false;
        }

        if (tokenStarted)
            result.Add(current.ToString());

        foreach (string argument in result)
        {
            if (argument.IndexOfAny(new[] { '\0', '\r', '\n' }) >= 0)
            {
                error = "Аргумент содержит недопустимый управляющий символ перевода строки.";
                return false;
            }
        }

        arguments = result;
        return true;
    }

    /// <summary>
    /// Returns user arguments that conflict with model, context, GPU layers, host, or port
    /// managed by LAP. Both separate values and "--option=value" forms are checked.
    /// </summary>
    public static IReadOnlyList<string> FindConflicts(IEnumerable<string> arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);

        var conflicts = new List<string>();
        foreach (string argument in arguments)
        {
            if (IsManagedOptionConflict(argument))
                conflicts.Add(argument);
        }

        return conflicts;
    }

    /// <summary>Formats parsed arguments for readable logging; values with spaces are quoted.</summary>
    public static string FormatForLog(IEnumerable<string> arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);

        return string.Join(" ", arguments.Select(FormatArgument));
    }

    private static string FormatArgument(string argument)
    {
        if (argument.Length == 0)
            return "\"\"";

        if (argument.All(character => !char.IsWhiteSpace(character) && character != '"'))
            return argument;

        return "\"" + argument.Replace("\"", "\\\"") + "\"";
    }

    private static bool IsManagedOptionConflict(string argument)
    {
        if (string.IsNullOrWhiteSpace(argument))
            return false;

        string token = argument.Trim();
        int equalsIndex = token.IndexOf('=');
        string option = equalsIndex > 0 ? token[..equalsIndex] : token;

        if (LapManagedOptions.Contains(option))
            return true;

        // Short options with an attached numeric value, for example -c4096 or -ngl20.
        if (token.StartsWith("-c", StringComparison.OrdinalIgnoreCase) &&
            token.Length > 2 && char.IsDigit(token[2]))
        {
            return true;
        }

        if (token.StartsWith("-ngl", StringComparison.OrdinalIgnoreCase) &&
            token.Length > 4 && char.IsDigit(token[4]))
        {
            return true;
        }

        return false;
    }
}
