using System.Globalization;
using System.Text;

namespace LAP.Models.Images;

/// <summary>
/// Формирует аргументы CLI stable-diffusion.cpp (sd-cli / sd) и разбирает
/// спецификацию модели: один файл чекпоинта (SD 1.5, SDXL и т.п.) или набор
/// компонентов (--diffusion-model, --clip_l, --clip_g, --t5xxl, --llm, --vae и др.).
/// </summary>
public static class StableDiffusionCommandLine
{
    private enum ModelOptionKind
    {
        /// <summary>Основной файл модели: -m / --model или --diffusion-model.</summary>
        PrimaryFile,
        /// <summary>Файл компонента модели (text encoder, VAE и т.п.).</summary>
        File,
        /// <summary>Каталог (embeddings, LoRA и т.п.).</summary>
        Directory,
        /// <summary>Обычное значение без проверки файла (--vae-format, --backend и т.п.).</summary>
        Value
    }

    private static readonly Dictionary<string, ModelOptionKind> ModelOptions = new(StringComparer.OrdinalIgnoreCase)
    {
        ["-m"] = ModelOptionKind.PrimaryFile,
        ["--model"] = ModelOptionKind.PrimaryFile,
        ["--diffusion-model"] = ModelOptionKind.PrimaryFile,
        ["--high-noise-diffusion-model"] = ModelOptionKind.File,
        ["--clip_l"] = ModelOptionKind.File,
        ["--clip_g"] = ModelOptionKind.File,
        ["--clip_vision"] = ModelOptionKind.File,
        ["--t5xxl"] = ModelOptionKind.File,
        ["--llm"] = ModelOptionKind.File,
        ["--llm_vision"] = ModelOptionKind.File,
        ["--vae"] = ModelOptionKind.File,
        ["--taesd"] = ModelOptionKind.File,
        ["--tae"] = ModelOptionKind.File,
        ["--control-net"] = ModelOptionKind.File,
        ["--embd-dir"] = ModelOptionKind.Directory,
        ["--lora-model-dir"] = ModelOptionKind.Directory,
        ["--hires-upscalers-dir"] = ModelOptionKind.Directory,
        ["--vae-format"] = ModelOptionKind.Value,
        ["--model-args"] = ModelOptionKind.Value,
        ["--backend"] = ModelOptionKind.Value,
        ["--params-backend"] = ModelOptionKind.Value,
        ["--max-vram"] = ModelOptionKind.Value,
        ["--max-ram"] = ModelOptionKind.Value,
        ["--threads"] = ModelOptionKind.Value,
        ["-t"] = ModelOptionKind.Value,
    };

    /// <summary>
    /// Преобразует спецификацию модели в аргументы stable-diffusion.cpp.
    /// Один существующий файл становится "-m файл". Строка с параметрами
    /// (например, --diffusion-model, --clip_l, --t5xxl, --vae) разбирается как
    /// аргументы командной строки; кавычки поддерживаются.
    /// </summary>
    public static IReadOnlyList<string> ParseModelArguments(string modelSpec)
    {
        if (string.IsNullOrWhiteSpace(modelSpec))
        {
            throw new ArgumentException("Не задана модель stable-diffusion.cpp.");
        }

        string trimmed = modelSpec.Trim();
        if (File.Exists(trimmed))
        {
            IReadOnlyList<string> resolved = ResolveFlux2KleinComponents(trimmed);
            return resolved.Count > 0 ? resolved : new[] { "-m", trimmed };
        }

        List<string> tokens = Tokenize(trimmed);
        if (tokens.Count == 0)
        {
            throw new ArgumentException("Не задана модель stable-diffusion.cpp.");
        }

        if (tokens.Count == 1 && !tokens[0].StartsWith('-'))
        {
            if (!File.Exists(tokens[0]))
            {
                throw new ArgumentException($"Файл модели не найден: {tokens[0]}");
            }

            IReadOnlyList<string> resolved = ResolveFlux2KleinComponents(tokens[0]);
            return resolved.Count > 0 ? resolved : new[] { "-m", tokens[0] };
        }

        var result = new List<string>();
        bool hasPrimaryModel = false;
        for (int index = 0; index < tokens.Count; index++)
        {
            string token = tokens[index];
            if (!token.StartsWith('-'))
            {
                throw new ArgumentException(
                    $"Некорректная спецификация модели: ожидается параметр, получено «{token}». " +
                    "Укажи один файл чекпоинта или параметры компонентов, например: " +
                    "--diffusion-model \"model.gguf\" --clip_l \"clip_l.safetensors\" --t5xxl \"t5xxl.gguf\" --vae \"ae.safetensors\".");
            }

            string key = token;
            string? value = null;
            int equalsIndex = token.IndexOf('=');
            if (token.StartsWith("--", StringComparison.Ordinal) && equalsIndex > 0)
            {
                key = token[..equalsIndex];
                value = token[(equalsIndex + 1)..];
            }

            if (!ModelOptions.TryGetValue(key, out ModelOptionKind kind))
            {
                throw new ArgumentException(
                    $"Неизвестный параметр модели «{key}». Поддерживаются -m/--model, --diffusion-model, " +
                    "--clip_l, --clip_g, --t5xxl, --llm, --llm_vision, --vae, --model-args и другие параметры компонентов stable-diffusion.cpp.");
            }

            // Ключи CLI чувствительны к регистру — приводим к каноническому виду.
            key = key.ToLowerInvariant();

            if (value is null)
            {
                if (index + 1 >= tokens.Count)
                {
                    throw new ArgumentException($"Параметр «{token}» требует значение.");
                }

                value = tokens[++index];
            }

            if (string.IsNullOrWhiteSpace(value))
            {
                throw new ArgumentException($"Параметр «{key}» имеет пустое значение.");
            }

            switch (kind)
            {
                case ModelOptionKind.PrimaryFile:
                    if (!File.Exists(value))
                    {
                        throw new ArgumentException($"Файл модели не найден: {value}");
                    }
                    hasPrimaryModel = true;
                    break;
                case ModelOptionKind.File:
                    if (!File.Exists(value))
                    {
                        throw new ArgumentException($"Файл компонента модели не найден: {value}");
                    }
                    break;
                case ModelOptionKind.Directory:
                    if (!Directory.Exists(value))
                    {
                        throw new ArgumentException($"Каталог не найден: {value}");
                    }
                    break;
            }

            result.Add(key);
            result.Add(value);
        }

                    if (!hasPrimaryModel)
            {
                throw new ArgumentException(
                    "Не указан основной файл модели. Добавь -m <чекпоинт> или --diffusion-model <модель> " +
                    "и при необходимости компоненты --clip_l, --clip_g, --t5xxl, --llm, --llm_vision, --vae. " +
                    "Вспомогательный текстовый энкодер (например, Qwen2.5-VL) указывается через --llm, а не как основная модель.");
            }

        return result;
    }

    /// <summary>
    /// Flux.2 Klein — отдельная diffusion-модель: ей нужны текстовый энкодер
    /// (Qwen3, --llm) и VAE (--vae). Если в спецификации указан только файл
    /// diffusion-модели, компоненты находятся в соседних каталогах text_encoders
    /// и vae рядом с файлом или его родительским каталогом.
    /// </summary>
    private static IReadOnlyList<string> ResolveFlux2KleinComponents(string modelFilePath)
    {
        if (!string.Equals(Path.GetExtension(modelFilePath), ".gguf", StringComparison.OrdinalIgnoreCase))
        {
            return Array.Empty<string>();
        }

        string fileName = Path.GetFileName(modelFilePath);
        bool isFlux2Klein =
            fileName.Contains("flux-2-klein", StringComparison.OrdinalIgnoreCase) ||
            fileName.Contains("flux2-klein", StringComparison.OrdinalIgnoreCase);
        if (!isFlux2Klein)
        {
            return Array.Empty<string>();
        }

        string? modelDirectory = Path.GetDirectoryName(modelFilePath);
        if (string.IsNullOrEmpty(modelDirectory))
        {
            return Array.Empty<string>();
        }

        var roots = new List<string> { modelDirectory };
        string? parent = Path.GetDirectoryName(modelDirectory);
        if (!string.IsNullOrEmpty(parent))
        {
            roots.Add(parent);
        }

        foreach (string root in roots)
        {
            string? llmPath = FindComponentFile(Path.Combine(root, "text_encoders"), ".gguf", "qwen3");
            string? vaePath =
                FindComponentFile(Path.Combine(root, "vae"), ".safetensors", "flux2") ??
                FindComponentFile(Path.Combine(root, "vae"), ".gguf", "flux2");
            if (llmPath is null || vaePath is null)
            {
                continue;
            }

            return new[] { "--diffusion-model", modelFilePath, "--llm", llmPath, "--vae", vaePath };
        }

        return Array.Empty<string>();
    }

    private static string? FindComponentFile(string directory, string extension, string preferredNamePart)
    {
        if (!Directory.Exists(directory))
        {
            return null;
        }

        string[] files;
        try
        {
            files = Directory.GetFiles(directory, "*" + extension, SearchOption.TopDirectoryOnly);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return null;
        }

        if (files.Length == 0)
        {
            return null;
        }

        Array.Sort(files, StringComparer.OrdinalIgnoreCase);
        foreach (string file in files)
        {
            if (Path.GetFileName(file).Contains(preferredNamePart, StringComparison.OrdinalIgnoreCase))
            {
                return file;
            }
        }

        return files[0];
    }

    /// <summary>
    /// Собирает полный список аргументов для одного запуска sd-cli / sd.
    /// </summary>
    public static IReadOnlyList<string> BuildArguments(ImageGenerationRequest generation, string outputPath, int imageIndex)
    {
        ArgumentNullException.ThrowIfNull(generation);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);

        var arguments = new List<string>();
        arguments.AddRange(ParseModelArguments(generation.ModelPath));

        if (!string.IsNullOrWhiteSpace(generation.ReferenceImagePath))
        {
            string referenceImagePath = generation.ReferenceImagePath.Trim();
            if (!File.Exists(referenceImagePath))
            {
                throw new ArgumentException($"Файл исходного изображения не найден: {referenceImagePath}");
            }

            arguments.Add("-r");
            arguments.Add(referenceImagePath);
        }

        arguments.Add("-p");
        arguments.Add(generation.Prompt);

        if (!string.IsNullOrWhiteSpace(generation.NegativePrompt))
        {
            arguments.Add("-n");
            arguments.Add(generation.NegativePrompt);
        }

        arguments.Add("-W");
        arguments.Add(generation.Width.ToString(CultureInfo.InvariantCulture));
        arguments.Add("-H");
        arguments.Add(generation.Height.ToString(CultureInfo.InvariantCulture));

        // В актуальном CLI stable-diffusion.cpp шаги — только --steps
        // (короткий ключ -s означает --seed).
        arguments.Add("--steps");
        arguments.Add(generation.Steps.ToString(CultureInfo.InvariantCulture));

        arguments.Add("--cfg-scale");
        arguments.Add(generation.CfgScale.ToString(CultureInfo.InvariantCulture));

        // При фиксированном seed каждое следующее изображение серии получает
        // следующий seed; отрицательный seed означает случайный выбор движком.
        long seed = generation.Seed < 0 ? -1 : generation.Seed + imageIndex;
        arguments.Add("--seed");
        arguments.Add(seed.ToString(CultureInfo.InvariantCulture));

        if (!string.IsNullOrWhiteSpace(generation.SamplingMethod))
        {
            arguments.Add("--sampling-method");
            arguments.Add(generation.SamplingMethod.Trim());
        }

        arguments.AddRange(ParseAdditionalArguments(generation.ExtraArguments));

        arguments.Add("-o");
        arguments.Add(outputPath);
        return arguments;
    }

    /// <summary>
    /// Собирает аргументы режима standalone upscale (ESRGAN) для sd-cli:
    /// -M upscale --upscale-model ... -i <исходное изображение> -o <результат>.
    /// </summary>
    public static IReadOnlyList<string> BuildUpscaleArguments(
        string inputImagePath,
        string upscaleModelPath,
        int repeats,
        int tileSize,
        string outputPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(inputImagePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(upscaleModelPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        if (repeats is < 1 or > 4)
            throw new ArgumentOutOfRangeException(nameof(repeats), "Повторов upscale должно быть от 1 до 4.");
        if (tileSize is < 32 or > 2048)
            throw new ArgumentOutOfRangeException(nameof(tileSize), "Размер тайла upscale должен быть от 32 до 2048.");

        return new[]
        {
            "-M", "upscale",
            "--upscale-model", upscaleModelPath,
            "--upscale-repeats", repeats.ToString(CultureInfo.InvariantCulture),
            "--upscale-tile-size", tileSize.ToString(CultureInfo.InvariantCulture),
            "-i", inputImagePath,
            "-o", outputPath
        };
    }

    /// <summary>
    /// Разбирает дополнительные аргументы stable-diffusion.cpp, например:
    /// "--flow-shift 3 --offload-to-cpu".
    /// </summary>
    public static IReadOnlyList<string> ParseAdditionalArguments(string? argumentsText)
    {
        if (string.IsNullOrWhiteSpace(argumentsText))
        {
            return Array.Empty<string>();
        }

        return Tokenize(argumentsText.Trim());
    }

    /// <summary>
    /// Возвращает путь к основному файлу модели (-m / --model / --diffusion-model).
    /// </summary>
    public static string GetPrimaryModelPath(string modelSpec)
    {
        IReadOnlyList<string> arguments = ParseModelArguments(modelSpec);
        for (int index = 0; index + 1 < arguments.Count; index++)
        {
            if (arguments[index] is "-m" or "--model" or "--diffusion-model")
            {
                return arguments[index + 1];
            }
        }

        return string.Empty;
    }

    /// <summary>
    /// Короткое имя модели для истории генераций.
    /// </summary>
    public static string GetModelDisplayName(string modelSpec)
    {
        if (string.IsNullOrWhiteSpace(modelSpec))
        {
            return string.Empty;
        }

        try
        {
            IReadOnlyList<string> arguments = ParseModelArguments(modelSpec);
            for (int index = 0; index + 1 < arguments.Count; index++)
            {
                if (arguments[index] is "-m" or "--model" or "--diffusion-model")
                {
                    return Path.GetFileName(arguments[index + 1]);
                }
            }
        }
        catch (ArgumentException)
        {
            // Спецификация могла устареть (файл удалён) — показываем как есть.
        }

        string trimmed = modelSpec.Trim();
        string unquoted = trimmed.Trim('"', '\'');
        string fileName = Path.GetFileName(unquoted);
        return string.IsNullOrWhiteSpace(fileName) ? trimmed : fileName;
    }

    /// <summary>
    /// Представляет аргументы одной строкой для журнала (без секретов).
    /// </summary>
    public static string FormatArguments(IEnumerable<string> arguments)
    {
        return string.Join(" ", arguments.Select(QuoteIfNeeded));
    }

    private static string QuoteIfNeeded(string argument)
    {
        if (argument.Length == 0 || argument.Any(char.IsWhiteSpace) || argument.Contains('"'))
        {
            return "\"" + argument.Replace("\"", "\\\"") + "\"";
        }

        return argument;
    }

    private static List<string> Tokenize(string text)
    {
        var tokens = new List<string>();
        var current = new StringBuilder();
        char quote = '\0';
        bool hasToken = false;

        foreach (char symbol in text)
        {
            if (quote != '\0')
            {
                if (symbol == quote)
                {
                    quote = '\0';
                }
                else
                {
                    current.Append(symbol);
                }
                continue;
            }

            if (symbol is '"' or '\'')
            {
                quote = symbol;
                hasToken = true;
                continue;
            }

            if (char.IsWhiteSpace(symbol))
            {
                if (hasToken)
                {
                    tokens.Add(current.ToString());
                    current.Clear();
                    hasToken = false;
                }
                continue;
            }

            current.Append(symbol);
            hasToken = true;
        }

        if (quote != '\0')
        {
            throw new ArgumentException("Незакрытая кавычка в спецификации модели.");
        }

        if (hasToken)
        {
            tokens.Add(current.ToString());
        }

        return tokens;
    }
}
