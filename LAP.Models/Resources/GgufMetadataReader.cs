using System.Text;

namespace LAP.Models.Resources;

/// <summary>Strict, bounded reader for GGUF v2/v3 resource metadata.</summary>
public sealed class GgufMetadataReader
{
    private const uint Magic = 0x46554747; // GGUF, little-endian
    private const ulong MaxMetadataEntries = 1_000_000;
    private const ulong MaxStringBytes = 4 * 1024 * 1024;
    private const ulong MaxArrayElements = 1_000_000;
    // 16 MiB accommodates ordinary model architecture/parameter metadata with
    // substantial headroom. Large tokenizer arrays are streamed and do not count
    // as decoded allocations because their values are not retained.
    private const ulong MaxDecodedMetadataAllocationBytes = 16 * 1024 * 1024;
    private const ulong EstimatedPerKeyOverheadBytes = 256;
    private const ulong EstimatedRetainedScalarBytes = 32;

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public ModelResourceInfo Read(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
        var allocationBudget = new MetadataAllocationBudget(MaxDecodedMetadataAllocationBytes);

        var fileLength = stream.Length;
        allocationBudget.Consume(1_024, "metadata reader containers");
        EnsureRemaining(stream, 24, "GGUF header");
        if (reader.ReadUInt32() != Magic)
        {
            throw new InvalidDataException("Invalid GGUF magic value.");
        }

        var version = reader.ReadUInt32();
        if (version is < 2 or > 3)
        {
            throw new InvalidDataException($"Unsupported GGUF version: {version}.");
        }

        // The tensor count is an opaque header value here. It is not used to size
        // allocations or to inspect the tensor section.
        _ = reader.ReadUInt64();
        var metadataCount = reader.ReadUInt64();
        if (metadataCount > MaxMetadataEntries)
        {
            throw new InvalidDataException("GGUF metadata entry count exceeds the supported limit.");
        }

        var seenKeys = new HashSet<string>(StringComparer.Ordinal);
        string? architecture = null;
        object? parameterCountValue = null;
        var layerCountCandidates = new Dictionary<string, object?>(StringComparer.Ordinal);
        var contextLengthCandidates = new Dictionary<string, object?>(StringComparer.Ordinal);

        for (ulong i = 0; i < metadataCount; i++)
        {
            var key = ReadString(reader, stream, allocationBudget);
            if (string.IsNullOrEmpty(key))
            {
                throw new InvalidDataException("GGUF metadata keys cannot be empty.");
            }

            allocationBudget.Consume(EstimatedPerKeyOverheadBytes, "metadata key tracking");
            if (!seenKeys.Add(key))
            {
                throw new InvalidDataException($"Duplicate GGUF metadata key: {key}.");
            }

            EnsureRemaining(stream, sizeof(uint), "metadata value type");
            var type = reader.ReadUInt32();
            var isArchitecture = string.Equals(key, "general.architecture", StringComparison.Ordinal);
            var isParameterCount = string.Equals(key, "general.parameter_count", StringComparison.Ordinal);
            var isLayerCount = key.EndsWith(".block_count", StringComparison.Ordinal);
            var isContextLength = key.EndsWith(".context_length", StringComparison.Ordinal);
            var retainValue = (isArchitecture && type == 8)
                || (isParameterCount && IsIntegerType(type))
                || (isLayerCount && IsIntegerType(type))
                || (isContextLength && IsIntegerType(type));
            if (retainValue)
            {
                allocationBudget.Consume(EstimatedRetainedScalarBytes, "retained resource metadata value");
            }
            var value = ReadValue(reader, stream, allocationBudget, type, 0, retainValue);

            if (isArchitecture)
            {
                architecture = value as string;
            }
            else if (isParameterCount)
            {
                parameterCountValue = value;
            }
            else if (isLayerCount && IsIntegerType(type))
            {
                layerCountCandidates.Add(key, value);
            }
            else if (isContextLength && IsIntegerType(type))
            {
                contextLengthCandidates.Add(key, value);
            }
        }

        if (stream.Position > fileLength)
        {
            throw new InvalidDataException("GGUF metadata extends beyond the file boundary.");
        }

        var contextLength = string.IsNullOrWhiteSpace(architecture)
            ? null
            : GetArchitectureContextLength(contextLengthCandidates, architecture);
        var parameterCount = GetPositiveUInt64(parameterCountValue);
        var layerCount = string.IsNullOrWhiteSpace(architecture)
            ? null
            : GetArchitectureLayerCount(layerCountCandidates, architecture);
        var warnings = new List<string>();
        if (string.IsNullOrWhiteSpace(architecture))
        {
            warnings.Add("GGUF metadata does not contain a valid general.architecture string.");
        }
        if (layerCount is null && !string.IsNullOrWhiteSpace(architecture))
        {
            warnings.Add("GGUF metadata does not contain a valid layer count for the declared architecture.");
        }
        if (parameterCount is null)
        {
            warnings.Add("GGUF metadata does not contain a valid general.parameter_count; model size is unknown.");
        }
        if (contextLength is null)
        {
            warnings.Add("GGUF metadata does not contain a valid context_length for the declared architecture.");
        }

        var resourceMetadata = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (architecture is not null)
        {
            resourceMetadata.Add("general.architecture", architecture);
        }
        if (parameterCountValue is not null)
        {
            resourceMetadata.Add("general.parameter_count", parameterCountValue);
        }
        if (layerCount is not null && architecture is not null)
        {
            resourceMetadata.Add($"{architecture}.block_count", layerCount);
        }
        if (architecture is not null)
        {
            foreach (var candidate in contextLengthCandidates)
            {
                if (IsArchitectureContextKey(candidate.Key, architecture))
                {
                    resourceMetadata.Add(candidate.Key, candidate.Value);
                    break;
                }
            }
        }

        return new ModelResourceInfo(
            Path.GetFullPath(filePath),
            fileLength,
            architecture,
            parameterCount,
            contextLength,
            layerCount,
            resourceMetadata,
            MetadataReadComplete: true,
            warnings.AsReadOnly());
    }

    private static uint? GetArchitectureContextLength(
        IReadOnlyDictionary<string, object?> candidates,
        string architecture)
    {
        foreach (var candidate in candidates)
        {
            if (IsArchitectureContextKey(candidate.Key, architecture))
            {
                return GetPositiveUInt32(candidates, candidate.Key);
            }
        }
        return null;
    }

    private static uint? GetArchitectureLayerCount(
        IReadOnlyDictionary<string, object?> candidates,
        string architecture)
    {
        foreach (var candidate in candidates)
        {
            if (IsArchitectureBlockCountKey(candidate.Key, architecture))
            {
                return GetPositiveUInt32Value(candidate.Value);
            }
        }
        return null;
    }

    private static bool IsArchitectureBlockCountKey(string key, string architecture)
    {
        const string suffix = ".block_count";
        return key.Length == architecture.Length + suffix.Length
            && key.AsSpan(0, architecture.Length).SequenceEqual(architecture.AsSpan())
            && key.AsSpan(architecture.Length).SequenceEqual(suffix.AsSpan());
    }

    private static bool IsArchitectureContextKey(string key, string architecture)
    {
        const string suffix = ".context_length";
        return key.Length == architecture.Length + suffix.Length
            && key.AsSpan(0, architecture.Length).SequenceEqual(architecture.AsSpan())
            && key.AsSpan(architecture.Length).SequenceEqual(suffix.AsSpan());
    }

    private static object? ReadValue(
        BinaryReader reader,
        Stream stream,
        MetadataAllocationBudget allocationBudget,
        uint type,
        int depth,
        bool retain)
    {
        if (depth > 32)
        {
            throw new InvalidDataException("GGUF metadata array nesting is too deep.");
        }

        if (!retain)
        {
            SkipValue(reader, stream, allocationBudget, type, depth);
            return null;
        }

        return type switch
        {
            0 => ReadUnsignedNumber(reader, stream, 1),
            1 => ReadNumber(reader, stream, 1),
            2 => ReadUnsignedNumber(reader, stream, 2),
            3 => ReadNumber(reader, stream, 2),
            4 => ReadUnsignedNumber(reader, stream, 4),
            5 => ReadNumber(reader, stream, 4),
            6 => ReadSingle(reader, stream),
            7 => ReadBoolean(reader, stream),
            8 => ReadString(reader, stream, allocationBudget),
            9 => ReadArrayAndReturnNull(reader, stream, allocationBudget, depth + 1),
            10 => ReadUInt64(reader, stream),
            11 => ReadInt64(reader, stream),
            12 => ReadDouble(reader, stream),
            _ => throw new InvalidDataException($"Unsupported GGUF metadata value type: {type}.")
        };
    }

    private static object? ReadArrayAndReturnNull(
        BinaryReader reader,
        Stream stream,
        MetadataAllocationBudget allocationBudget,
        int depth)
    {
        ReadArray(reader, stream, allocationBudget, depth);
        return null;
    }

    private static void SkipValue(
        BinaryReader reader,
        Stream stream,
        MetadataAllocationBudget allocationBudget,
        uint type,
        int depth)
    {
        if (depth > 32)
        {
            throw new InvalidDataException("GGUF metadata array nesting is too deep.");
        }

        switch (type)
        {
            case 0:
            case 1:
                EnsureRemaining(stream, 1, "byte value");
                _ = reader.ReadByte();
                return;
            case 2:
            case 3:
                EnsureRemaining(stream, 2, "16-bit integer value");
                _ = reader.ReadUInt16();
                return;
            case 4:
            case 5:
            case 6:
                EnsureRemaining(stream, 4, "32-bit value");
                _ = reader.ReadUInt32();
                return;
            case 7:
                _ = ReadBoolean(reader, stream);
                return;
            case 8:
                SkipString(reader, stream);
                return;
            case 9:
                SkipArray(reader, stream, allocationBudget, depth + 1);
                return;
            case 10:
            case 11:
            case 12:
                EnsureRemaining(stream, 8, "64-bit value");
                _ = reader.ReadUInt64();
                return;
            default:
                throw new InvalidDataException($"Unsupported GGUF metadata value type: {type}.");
        }
    }

    private static void ReadArray(BinaryReader reader, Stream stream, MetadataAllocationBudget allocationBudget, int depth)
    {
        if (depth > 32)
        {
            throw new InvalidDataException("GGUF metadata array nesting is too deep.");
        }

        EnsureRemaining(stream, 12, "array header");
        var elementType = reader.ReadUInt32();
        var count = reader.ReadUInt64();
        if (elementType > 12)
        {
            throw new InvalidDataException($"Unsupported GGUF array element type: {elementType}.");
        }
        if (count > MaxArrayElements)
        {
            throw new InvalidDataException("GGUF metadata array exceeds the supported element limit.");
        }

        var minimumElementSize = elementType switch
        {
            0 or 1 or 7 => 1UL,
            2 or 3 => 2UL,
            4 or 5 or 6 => 4UL,
            8 => 8UL,
            9 => 12UL,
            _ => 8UL
        };
        var remainingBytes = (ulong)(stream.Length - stream.Position);
        var requiredMinimumBytes = (UInt128)count * minimumElementSize;
        if (requiredMinimumBytes > remainingBytes)
        {
            throw new InvalidDataException("GGUF metadata array length exceeds the remaining file data.");
        }

        // Arrays are not retained by Resource Manager. Decode/validate in place.
        for (ulong i = 0; i < count; i++)
        {
            if (elementType == 9)
            {
                SkipArray(reader, stream, allocationBudget, depth + 1);
            }
            else
            {
                SkipValue(reader, stream, allocationBudget, elementType, depth);
            }
        }
    }

    private static void SkipArray(BinaryReader reader, Stream stream, MetadataAllocationBudget allocationBudget, int depth)
    {
        ReadArray(reader, stream, allocationBudget, depth);
    }

    private static string ReadString(BinaryReader reader, Stream stream, MetadataAllocationBudget allocationBudget)
    {
        var byteLength = ReadStringLength(reader, stream);
        if (byteLength > MaxStringBytes)
        {
            throw new InvalidDataException("GGUF string exceeds the supported per-string limit.");
        }

        // Charge before allocating both the temporary byte buffer and decoded string.
        allocationBudget.Consume(EstimateStringAllocation(byteLength), "decoded string");
        var bytes = reader.ReadBytes(checked((int)byteLength));
        if ((ulong)bytes.Length != byteLength)
        {
            throw new InvalidDataException("GGUF string is truncated.");
        }

        try
        {
            return StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException ex)
        {
            throw new InvalidDataException("GGUF string contains invalid UTF-8.", ex);
        }
    }

    private static void SkipString(BinaryReader reader, Stream stream)
    {
        var byteLength = ReadStringLength(reader, stream);
        if (byteLength > MaxStringBytes)
        {
            throw new InvalidDataException("GGUF string exceeds the supported per-string limit.");
        }

        ValidateAndSkipUtf8(stream, byteLength);
    }

    private static ulong ReadStringLength(BinaryReader reader, Stream stream)
    {
        EnsureRemaining(stream, sizeof(ulong), "string length");
        var byteLength = reader.ReadUInt64();
        if (byteLength > (ulong)(stream.Length - stream.Position))
        {
            throw new InvalidDataException("GGUF string length exceeds the remaining file data.");
        }
        return byteLength;
    }

    private static void ValidateAndSkipUtf8(Stream stream, ulong byteLength)
    {
        var decoder = StrictUtf8.GetDecoder();
        Span<byte> byteBuffer = stackalloc byte[4096];
        Span<char> charBuffer = stackalloc char[4096];
        var remaining = byteLength;

        try
        {
            while (remaining > 0)
            {
                var chunkLength = (int)Math.Min((ulong)byteBuffer.Length, remaining);
                var read = stream.Read(byteBuffer[..chunkLength]);
                if (read == 0)
                {
                    throw new InvalidDataException("GGUF string is truncated.");
                }

                decoder.Convert(byteBuffer[..read], charBuffer, flush: false,
                    out var bytesUsed, out _, out var completed);
                if (bytesUsed != read)
                {
                    throw new InvalidDataException("Unable to validate skipped GGUF UTF-8 string.");
                }
                if (!completed)
                {
                    throw new InvalidDataException("Unable to complete skipped GGUF UTF-8 validation.");
                }
                remaining -= (ulong)read;
            }

            decoder.Convert(ReadOnlySpan<byte>.Empty, charBuffer, flush: true,
                out _, out _, out _);
        }
        catch (DecoderFallbackException ex)
        {
            throw new InvalidDataException("GGUF string contains invalid UTF-8.", ex);
        }
    }

    private static ulong EstimateStringAllocation(ulong byteLength)
    {
        // Temporary UTF-8 byte[] + at most one UTF-16 char per input byte + object overhead.
        return checked(byteLength * 3 + 64);
    }

    private static object ReadUnsignedNumber(BinaryReader reader, Stream stream, int byteCount)
    {
        EnsureRemaining(stream, byteCount, "unsigned integer value");
        return byteCount switch
        {
            1 => reader.ReadByte(),
            2 => reader.ReadUInt16(),
            4 => reader.ReadUInt32(),
            _ => throw new ArgumentOutOfRangeException(nameof(byteCount))
        };
    }

    private static bool ReadBoolean(BinaryReader reader, Stream stream)
    {
        EnsureRemaining(stream, 1, "boolean value");
        return reader.ReadByte() switch
        {
            0 => false,
            1 => true,
            _ => throw new InvalidDataException("Invalid GGUF boolean value.")
        };
    }

    private static object ReadNumber(BinaryReader reader, Stream stream, int byteCount)
    {
        EnsureRemaining(stream, byteCount, "integer value");
        return byteCount switch
        {
            1 => reader.ReadSByte(),
            2 => reader.ReadInt16(),
            4 => reader.ReadInt32(),
            8 => reader.ReadInt64(),
            _ => throw new ArgumentOutOfRangeException(nameof(byteCount))
        };
    }

    private static float ReadSingle(BinaryReader reader, Stream stream)
    {
        EnsureRemaining(stream, 4, "float value");
        return reader.ReadSingle();
    }

    private static double ReadDouble(BinaryReader reader, Stream stream)
    {
        EnsureRemaining(stream, 8, "double value");
        return reader.ReadDouble();
    }

    private static ulong ReadUInt64(BinaryReader reader, Stream stream)
    {
        EnsureRemaining(stream, 8, "unsigned integer value");
        return reader.ReadUInt64();
    }

    private static long ReadInt64(BinaryReader reader, Stream stream)
    {
        EnsureRemaining(stream, 8, "signed integer value");
        return reader.ReadInt64();
    }

    private static void EnsureRemaining(Stream stream, long required, string field)
    {
        if (required < 0 || stream.Position > stream.Length - required)
        {
            throw new InvalidDataException($"GGUF data is truncated while reading {field}.");
        }
    }

    private static uint? GetPositiveUInt32(IReadOnlyDictionary<string, object?> metadata, string key)
    {
        if (!metadata.TryGetValue(key, out var value))
        {
            return null;
        }
        return value switch
        {
            uint number when number > 0 => number,
            int number when number > 0 => (uint)number,
            ulong number when number is > 0 and <= uint.MaxValue => (uint)number,
            long number when number is > 0 and <= uint.MaxValue => (uint)number,
            _ => null
        };
    }

    private static uint? GetPositiveUInt32Value(object? value) => value switch
    {
        uint number when number > 0 => number,
        int number when number > 0 => (uint)number,
        ulong number when number is > 0 and <= uint.MaxValue => (uint)number,
        long number when number is > 0 and <= uint.MaxValue => (uint)number,
        _ => null
    };

    private static ulong? GetPositiveUInt64(object? value) => value switch
    {
        ulong number when number > 0 => number,
        long number when number > 0 => (ulong)number,
        uint number when number > 0 => number,
        int number when number > 0 => (ulong)number,
        _ => null
    };

    private static bool IsIntegerType(uint type) => type is 0 or 1 or 2 or 3 or 4 or 5 or 10 or 11;

    private sealed class MetadataAllocationBudget(ulong limit)
    {
        private ulong _used;

        public void Consume(ulong bytes, string allocation)
        {
            if (bytes > limit - _used)
            {
                throw new InvalidDataException(
                    $"GGUF decoded metadata allocation budget ({limit} bytes) exceeded while processing {allocation}.");
            }
            _used += bytes;
        }
    }
}
