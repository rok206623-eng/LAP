using System.Text;
using System.Text.Json;

namespace LAP.Models.Images;

/// <summary>
/// Проверяет основной файл модели по заголовку (имена тензоров), не запуская
/// генерацию. stable-diffusion.cpp определяет семейство модели по именам
/// тензоров, поэтому файл языковой модели (LLM) он загрузить не сможет.
/// </summary>
public static class StableDiffusionModelInspector
{
    private const uint GgufMagic = 0x46554747; // "GGUF", little-endian
    private const ulong MaxEntries = 1_000_000;
    private const ulong MaxStringBytes = 4 * 1024 * 1024;
    private const long MaxSafetensorsHeaderBytes = 256L * 1024 * 1024;

    private static readonly string[] DiffusionMarkers =
    [
        "model.diffusion_model",
        "diffusion_model.",
        "cond_stage_model",
        "conditioner.embedders",
        "first_stage_model",
        "double_blocks.",
        "single_blocks.",
        "joint_blocks.",
        "input_blocks.",
        "output_blocks.",
        "double_stream_modulation",
        "single_stream_modulation",
        "cap_embedder",
        "txt_in.",
        "img_in.",
        "time_embed.",
        "adaln",
        "context_embedder",
        "x_embedder",
        "patch_embed",
        "label_emb",
        "transformer_blocks",
        "cross_attn",
        "text_encoders.",
    ];

    private static readonly string[] LlmMarkers =
    [
        "blk.",
        "token_embd.",
        "tok_embeddings.",
        "output_norm.",
        "model.layers.",
        "lm_head.",
        "embed_tokens.",
        "mlp.gate_proj",
        "mlp.up_proj",
        "mlp.down_proj",
        "self_attn.",
        "attn_q.",
        "attn_k.",
        "attn_v.",
        "attn_output.",
        "ffn_gate.",
        "ffn_up.",
        "ffn_down.",
        "model.norm",
    ];

    private enum ModelKind
    {
        Unknown,
        Diffusion,
        LanguageModel,
    }

    /// <summary>
    /// Возвращает текст предупреждения, если файл похож на языковую модель (LLM),
    /// а не на модель Stable Diffusion. Возвращает null, если файл подходит или
    /// его тип определить нельзя.
    /// </summary>
    public static string? GetSuitabilityWarning(string modelFilePath)
    {
        if (string.IsNullOrWhiteSpace(modelFilePath) || !File.Exists(modelFilePath))
        {
            return null;
        }

        string extension = Path.GetExtension(modelFilePath);
        ModelKind kind;
        try
        {
            if (string.Equals(extension, ".gguf", StringComparison.OrdinalIgnoreCase))
            {
                kind = InspectGguf(modelFilePath);
            }
            else if (string.Equals(extension, ".safetensors", StringComparison.OrdinalIgnoreCase))
            {
                kind = InspectSafetensors(modelFilePath);
            }
            else
            {
                return null;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
            or JsonException or NotSupportedException or ArgumentException)
        {
            // Заголовок файла не прочитать — это задача движка, не блокируем генерацию.
            return null;
        }

        if (kind != ModelKind.LanguageModel)
        {
            return null;
        }

        string fileName = Path.GetFileName(modelFilePath);
        return $"Файл «{fileName}» — это языковая модель (LLM), а не основная diffusion-модель. " +
               "stable-diffusion.cpp не сможет определить семейство такой модели как основной. " +
               "Если это вспомогательный текст-энкодер (например, Qwen2.5-VL для Qwen-Image-Edit), укажи его " +
               "в поле модели через --llm, а основную модель — через --diffusion-model (при необходимости --vae и --llm_vision). " +
               "Для обычной генерации выбери чекпоинт SD 1.5, SDXL, Flux и т.п.";
    }

    private static ModelKind InspectGguf(string filePath)
    {
        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024);
        using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);

        if (stream.Length < 24 || reader.ReadUInt32() != GgufMagic)
        {
            return ModelKind.Unknown;
        }

        uint version = reader.ReadUInt32();
        if (version is < 2 or > 3)
        {
            return ModelKind.Unknown;
        }

        ulong tensorCount = reader.ReadUInt64();
        ulong metadataCount = reader.ReadUInt64();
        if (metadataCount > MaxEntries)
        {
            return ModelKind.Unknown;
        }

        for (ulong index = 0; index < metadataCount; index++)
        {
            if (!SkipGgufValue(reader, stream, type: 8, depth: 0)) // ключ — строка
            {
                return ModelKind.Unknown;
            }

            if (!HasRemaining(stream, sizeof(uint)))
            {
                return ModelKind.Unknown;
            }

            uint valueType = reader.ReadUInt32();
            if (!SkipGgufValue(reader, stream, valueType, 0))
            {
                return ModelKind.Unknown;
            }
        }

        if (tensorCount > MaxEntries)
        {
            return ModelKind.Unknown;
        }

        bool sawLlm = false;
        for (ulong index = 0; index < tensorCount; index++)
        {
            if (!HasRemaining(stream, sizeof(ulong)))
            {
                break;
            }

            ulong nameLength = reader.ReadUInt64();
            if (nameLength == 0 || nameLength > MaxStringBytes || nameLength > (ulong)(stream.Length - stream.Position))
            {
                break;
            }

            string name = Encoding.UTF8.GetString(reader.ReadBytes(checked((int)nameLength)));
            ModelKind marker = ClassifyName(name);
            if (marker == ModelKind.Diffusion)
            {
                return ModelKind.Diffusion;
            }
            if (marker == ModelKind.LanguageModel)
            {
                sawLlm = true;
            }

            if (!HasRemaining(stream, sizeof(uint)))
            {
                break;
            }

            uint dimensions = reader.ReadUInt32();
            if (dimensions > 64)
            {
                break;
            }

            long skip = (long)dimensions * sizeof(ulong) + sizeof(uint) + sizeof(ulong);
            if (!HasRemaining(stream, skip))
            {
                break;
            }

            stream.Seek(skip, SeekOrigin.Current);
        }

        return sawLlm ? ModelKind.LanguageModel : ModelKind.Unknown;
    }

    private static ModelKind InspectSafetensors(string filePath)
    {
        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length < 8)
        {
            return ModelKind.Unknown;
        }

        using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
        ulong headerLength = reader.ReadUInt64();
        if (headerLength == 0 || headerLength > MaxSafetensorsHeaderBytes ||
            headerLength > (ulong)(stream.Length - stream.Position))
        {
            return ModelKind.Unknown;
        }

        byte[] headerBytes = reader.ReadBytes(checked((int)headerLength));
        using JsonDocument document = JsonDocument.Parse(headerBytes);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            return ModelKind.Unknown;
        }

        bool sawLlm = false;
        foreach (JsonProperty property in document.RootElement.EnumerateObject())
        {
            if (string.Equals(property.Name, "__metadata__", StringComparison.Ordinal))
            {
                continue;
            }

            ModelKind marker = ClassifyName(property.Name);
            if (marker == ModelKind.Diffusion)
            {
                return ModelKind.Diffusion;
            }
            if (marker == ModelKind.LanguageModel)
            {
                sawLlm = true;
            }
        }

        return sawLlm ? ModelKind.LanguageModel : ModelKind.Unknown;
    }

    private static ModelKind ClassifyName(string name)
    {
        foreach (string marker in DiffusionMarkers)
        {
            if (name.Contains(marker, StringComparison.OrdinalIgnoreCase))
            {
                return ModelKind.Diffusion;
            }
        }

        foreach (string marker in LlmMarkers)
        {
            if (name.Contains(marker, StringComparison.OrdinalIgnoreCase))
            {
                return ModelKind.LanguageModel;
            }
        }

        return ModelKind.Unknown;
    }

    private static bool SkipGgufValue(BinaryReader reader, Stream stream, uint type, int depth)
    {
        if (depth > 32)
        {
            return false;
        }

        switch (type)
        {
            case 0:
            case 1:
            case 7:
                return SkipBytes(stream, 1);
            case 2:
            case 3:
                return SkipBytes(stream, 2);
            case 4:
            case 5:
            case 6:
                return SkipBytes(stream, 4);
            case 8:
            {
                if (!HasRemaining(stream, sizeof(ulong)))
                {
                    return false;
                }

                ulong length = reader.ReadUInt64();
                if (length > MaxStringBytes || length > (ulong)(stream.Length - stream.Position))
                {
                    return false;
                }

                stream.Seek((long)length, SeekOrigin.Current);
                return true;
            }
            case 9:
            {
                if (!HasRemaining(stream, sizeof(uint) + sizeof(ulong)))
                {
                    return false;
                }

                uint elementType = reader.ReadUInt32();
                ulong count = reader.ReadUInt64();
                if (elementType > 12 || count > MaxEntries)
                {
                    return false;
                }

                if (elementType == 8)
                {
                    // Большие строковые массивы (токенизаторы LLM) пропускаем без чтения данных.
                    for (ulong index = 0; index < count; index++)
                    {
                        if (!HasRemaining(stream, sizeof(ulong)))
                        {
                            return false;
                        }

                        ulong length = reader.ReadUInt64();
                        if (length > MaxStringBytes || length > (ulong)(stream.Length - stream.Position))
                        {
                            return false;
                        }

                        stream.Seek((long)length, SeekOrigin.Current);
                    }

                    return true;
                }

                for (ulong index = 0; index < count; index++)
                {
                    if (elementType == 9)
                    {
                        // Вложенные массивы в GGUF не используются, но обработаем безопасно.
                        return false;
                    }

                    if (!SkipGgufValue(reader, stream, elementType, depth + 1))
                    {
                        return false;
                    }
                }

                return true;
            }
            case 10:
            case 11:
            case 12:
                return SkipBytes(stream, 8);
            default:
                return false;
        }
    }

    private static bool HasRemaining(Stream stream, long bytes)
    {
        return bytes >= 0 && stream.Position <= stream.Length - bytes;
    }

    private static bool SkipBytes(Stream stream, long bytes)
    {
        if (!HasRemaining(stream, bytes))
        {
            return false;
        }

        stream.Seek(bytes, SeekOrigin.Current);
        return true;
    }
}
