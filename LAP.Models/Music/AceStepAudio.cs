using System.Text;

namespace LAP.Models.Music;

/// <summary>Часть ответа acestep.cpp: аудио трека или скрытый latent.</summary>
public sealed record AceStepAudioPart(string ContentType, byte[] Data)
{
    public bool IsAudio => ContentType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Разбор ответа GET /job?id=N&amp;result=1. Сервер отвечает multipart/mixed:
/// на каждый трек — часть audio/* (mp3 или wav) и часть с latent.
/// </summary>
public static class AceStepMultipart
{
    private static readonly byte[] HeaderSeparator = Encoding.ASCII.GetBytes("\r\n\r\n");

    /// <param name="body">Тело ответа.</param>
    /// <param name="contentType">Значение заголовка Content-Type ответа (с boundary).</param>
    public static IReadOnlyList<AceStepAudioPart> Parse(byte[] body, string? contentType)
    {
        if (body.Length == 0)
            return Array.Empty<AceStepAudioPart>();

        string? boundary = TryReadBoundary(contentType);
        if (string.IsNullOrWhiteSpace(boundary))
        {
            // Одна часть без multipart: тело — сам аудиофайл.
            return new[] { new AceStepAudioPart(contentType ?? string.Empty, body) };
        }

        byte[] delimiter = Encoding.ASCII.GetBytes("--" + boundary);
        var parts = new List<AceStepAudioPart>();
        int position = IndexOf(body, delimiter, 0, body.Length);
        while (position >= 0)
        {
            int contentStart = position + delimiter.Length;
            int next = IndexOf(body, delimiter, contentStart, body.Length);
            int contentEnd = next >= 0 ? next : body.Length;

            AddPart(body, contentStart, contentEnd, parts);

            if (next < 0)
                break;

            position = next;
        }

        return parts;
    }

    /// <summary>Первая аудио-часть ответа; если заголовков нет — первая непустая часть.</summary>
    public static AceStepAudioPart? PickAudioPart(IReadOnlyList<AceStepAudioPart> parts)
    {
        if (parts.Count == 0)
            return null;

        foreach (AceStepAudioPart part in parts)
        {
            if (part.IsAudio && part.Data.Length > 0)
                return part;
        }

        foreach (AceStepAudioPart part in parts)
        {
            if (part.Data.Length > 0)
                return part;
        }

        return null;
    }

    /// <summary>
    /// Длительность RIFF/WAVE по заголовку (data size / byte rate).
    /// null — формат не WAV или заголовок не разобран.
    /// </summary>
    public static double? TryReadWavDurationSeconds(byte[] data)
    {
        if (data.Length < 44 ||
            data[0] != 'R' || data[1] != 'I' || data[2] != 'F' || data[3] != 'F' ||
            data[8] != 'W' || data[9] != 'A' || data[10] != 'V' || data[11] != 'E')
        {
            return null;
        }

        long byteRate = 0;
        long dataSize = 0;
        int position = 12;
        while (position + 8 <= data.Length)
        {
            string chunkId = Encoding.ASCII.GetString(data, position, 4);
            int chunkSize = ReadInt32(data, position + 4);
            int chunkStart = position + 8;
            if (chunkSize < 0 || chunkStart > data.Length)
                break;

            if (chunkId is "fmt " && chunkStart + 16 <= data.Length)
            {
                int channels = ReadUInt16(data, chunkStart + 2);
                int sampleRate = ReadInt32(data, chunkStart + 4);
                int declaredByteRate = ReadInt32(data, chunkStart + 8);
                int bitsPerSample = ReadUInt16(data, chunkStart + 14);
                byteRate = declaredByteRate > 0
                    ? declaredByteRate
                    : (long)sampleRate * Math.Max(1, channels) * Math.Max(1, bitsPerSample / 8);
            }
            else if (chunkId is "data")
            {
                dataSize = Math.Min(chunkSize, data.Length - chunkStart);
                break;
            }

            position = chunkStart + chunkSize + (chunkSize & 1);
        }

        if (byteRate <= 0 || dataSize <= 0)
            return null;

        return (double)dataSize / byteRate;
    }

    private static void AddPart(byte[] body, int contentStart, int contentEnd, List<AceStepAudioPart> parts)
    {
        int begin = contentStart;
        while (begin < contentEnd && (body[begin] == '\r' || body[begin] == '\n'))
            begin++;

        int separator = IndexOf(body, HeaderSeparator, begin, contentEnd);
        if (separator < 0)
            return;

        int bodyStart = separator + HeaderSeparator.Length;
        int bodyEnd = contentEnd;
        if (bodyEnd - bodyStart >= 2 && body[bodyEnd - 1] == '\n' && body[bodyEnd - 2] == '\r')
            bodyEnd -= 2;

        if (bodyEnd <= bodyStart)
            return;

        string headers = Encoding.ASCII.GetString(body, begin, separator - begin);
        parts.Add(new AceStepAudioPart(ReadHeader(headers, "Content-Type") ?? string.Empty, body[bodyStart..bodyEnd]));
    }

    private static string? ReadHeader(string headers, string name)
    {
        foreach (string line in headers.Split('\n'))
        {
            string trimmed = line.Trim();
            int colon = trimmed.IndexOf(':');
            if (colon <= 0)
                continue;

            if (string.Equals(trimmed[..colon].Trim(), name, StringComparison.OrdinalIgnoreCase))
                return trimmed[(colon + 1)..].Trim();
        }

        return null;
    }

    private static string? TryReadBoundary(string? contentType)
    {
        if (string.IsNullOrWhiteSpace(contentType) ||
            !contentType.Contains("boundary=", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        int index = contentType.IndexOf("boundary=", StringComparison.OrdinalIgnoreCase) + "boundary=".Length;
        int end = contentType.IndexOf(';', index);
        string value = (end >= 0 ? contentType[index..end] : contentType[index..]).Trim();
        if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
            value = value[1..^1];

        return value.Length == 0 ? null : value;
    }

    private static int IndexOf(byte[] haystack, byte[] needle, int start, int end)
    {
        if (needle.Length == 0 || start < 0)
            return -1;

        int last = end - needle.Length;
        for (int index = start; index <= last; index++)
        {
            if (haystack[index] != needle[0])
                continue;

            int offset = 1;
            while (offset < needle.Length && haystack[index + offset] == needle[offset])
                offset++;

            if (offset == needle.Length)
                return index;
        }

        return -1;
    }

    private static int ReadInt32(byte[] data, int offset) =>
        data[offset] | (data[offset + 1] << 8) | (data[offset + 2] << 16) | (data[offset + 3] << 24);

    private static int ReadUInt16(byte[] data, int offset) =>
        data[offset] | (data[offset + 1] << 8);
}
