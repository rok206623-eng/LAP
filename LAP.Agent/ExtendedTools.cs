using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LAP.Agent;

/// <summary>UI-сервис для инструмента AskUser: задаёт вопрос пользователю и возвращает ответ.</summary>
public interface IAgentUserQuestionService
{
    Task<string?> AskAsync(string question, CancellationToken cancellationToken = default);
}

/// <summary>Один пункт списка задач Agent (аналог todo-инструментов OpenCode).</summary>
public sealed record AgentTodoItem(string Content, string Status, string? Priority = null);

/// <summary>Список задач текущей сессии Agent. Живёт в памяти, пока открыто приложение.</summary>
public sealed class AgentTodoStore
{
    private readonly object _sync = new();
    private readonly List<AgentTodoItem> _items = new();

    public IReadOnlyList<AgentTodoItem> Get()
    {
        lock (_sync)
            return _items.ToArray();
    }

    public IReadOnlyList<AgentTodoItem> Replace(IEnumerable<AgentTodoItem> items)
    {
        lock (_sync)
        {
            _items.Clear();
            _items.AddRange(items);
            return _items.ToArray();
        }
    }
}

/// <summary>
/// Расширенные инструменты Agent в духе OpenCode: WebFetch, WebSearch, ApplyPatch, MultiEdit,
/// Grep, Glob, TodoWrite, TodoRead, AskUser. Все файловые операции ограничены разрешёнными каталогами.
/// </summary>
public static class ExtendedTools
{
    public const string WebFetchToolName = "WebFetch";
    public const string WebSearchToolName = "WebSearch";
    public const string ApplyPatchToolName = "ApplyPatch";
    public const string MultiEditToolName = "MultiEdit";
    public const string GrepToolName = "Grep";
    public const string GlobToolName = "Glob";
    public const string TodoWriteToolName = "TodoWrite";
    public const string TodoReadToolName = "TodoRead";
    public const string AskUserToolName = "AskUser";

    public static readonly IReadOnlyList<string> AllToolNames = Array.AsReadOnly(new[]
    {
        WebFetchToolName,
        WebSearchToolName,
        ApplyPatchToolName,
        MultiEditToolName,
        GrepToolName,
        GlobToolName,
        TodoWriteToolName,
        TodoReadToolName,
        AskUserToolName
    });

    public static IReadOnlyList<IAgentTool> CreateTools(
        FileSystemToolOptions fileSystemOptions,
        bool internetEnabled,
        bool extendedEnabled,
        IAgentUserQuestionService? questionService,
        AgentTodoStore? todoStore)
    {
        ArgumentNullException.ThrowIfNull(fileSystemOptions);

        var tools = new List<IAgentTool>();
        if (internetEnabled)
        {
            tools.Add(new WebFetchTool());
            tools.Add(new WebSearchTool());
        }

        if (extendedEnabled)
        {
            var fileSystem = new FileSystemTools.SafeFileSystem(fileSystemOptions);
            tools.Add(new ApplyPatchTool(fileSystem));
            tools.Add(new MultiEditTool(fileSystem));
            tools.Add(new GrepTool(fileSystem));
            tools.Add(new GlobTool(fileSystem));

            AgentTodoStore store = todoStore ?? new AgentTodoStore();
            tools.Add(new TodoWriteTool(store));
            tools.Add(new TodoReadTool(store));
            if (questionService is not null)
                tools.Add(new AskUserTool(questionService));
        }

        return Array.AsReadOnly(tools.ToArray());
    }

    private static readonly JsonSerializerOptions OutputJsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    // ------------------------------------------------------------------
    // WebFetch / WebSearch
    // ------------------------------------------------------------------

    private static HttpClient CreateHttpClient() =>
        new(new SocketsHttpHandler
        {
            AllowAutoRedirect = true,
            AutomaticDecompression = DecompressionMethods.All
        })
        {
            Timeout = Timeout.InfiniteTimeSpan
        };

    private static readonly HttpClient Http = CreateHttpClient();

    private static readonly Regex HtmlCommentRegex = new(
        "<!--.*?-->", RegexOptions.Singleline | RegexOptions.Compiled, TimeSpan.FromSeconds(2));

    private static readonly Regex HtmlHiddenBlockRegex = new(
        "<(script|style|noscript|svg|head)\\b[^>]*>.*?</\\1>",
        RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled,
        TimeSpan.FromSeconds(2));

    private static readonly Regex HtmlLineBreakRegex = new(
        "<(br|/p|/div|/li|/tr|/h[1-6]|/section|/article|/blockquote|/pre)\\b[^>]*>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        TimeSpan.FromSeconds(2));

    private static readonly Regex HtmlTagRegex = new(
        "<[^>]+>", RegexOptions.Singleline | RegexOptions.Compiled, TimeSpan.FromSeconds(2));

    private static readonly Regex SpacesRegex = new(
        "[ \\t]+", RegexOptions.Compiled, TimeSpan.FromSeconds(2));

    private static readonly Regex DuckDuckGoResultRegex = new(
        "<a\\s(?=[^>]*class=\"[^\"]*result__a)(?=[^>]*href=\"([^\"]+)\")[^>]*>(.*?)</a>",
        RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled,
        TimeSpan.FromSeconds(2));

    private static readonly Regex DuckDuckGoSnippetRegex = new(
        "<a\\s(?=[^>]*class=\"[^\"]*result__snippet)[^>]*>(.*?)</a>",
        RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled,
        TimeSpan.FromSeconds(2));

    private static readonly Regex UddgRegex = new(
        "uddg=([^&]+)", RegexOptions.Compiled, TimeSpan.FromSeconds(2));

    private static string StripTags(string html)
    {
        string text = HtmlTagRegex.Replace(html, " ");
        return WebUtility.HtmlDecode(text).Trim();
    }

    private static string HtmlToText(string html)
    {
        string text = HtmlCommentRegex.Replace(html, string.Empty);
        text = HtmlHiddenBlockRegex.Replace(text, string.Empty);
        text = HtmlLineBreakRegex.Replace(text, "\n");
        text = HtmlTagRegex.Replace(text, " ");
        text = WebUtility.HtmlDecode(text);
        text = text.Replace("\r\n", "\n").Replace('\r', '\n');

        var lines = new List<string>();
        foreach (string rawLine in text.Split('\n'))
        {
            string line = SpacesRegex.Replace(rawLine, " ").Trim();
            if (line.Length == 0)
            {
                if (lines.Count > 0 && lines[^1].Length > 0)
                    lines.Add(string.Empty);
                continue;
            }

            lines.Add(line);
        }

        while (lines.Count > 0 && lines[^1].Length == 0)
            lines.RemoveAt(lines.Count - 1);

        return string.Join('\n', lines);
    }

    private static async Task<string> ReadLimitedStringAsync(
        HttpContent content,
        int maxCharacters,
        CancellationToken cancellationToken)
    {
        long? declared = content.Headers.ContentLength;
        if (declared is > 8_000_000)
            throw new IOException("Response is too large to fetch.");

        await using Stream stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var builder = new StringBuilder();
        char[] buffer = new char[8192];
        while (builder.Length < maxCharacters)
        {
            int read = await reader.ReadAsync(
                buffer.AsMemory(0, Math.Min(buffer.Length, maxCharacters - builder.Length)),
                cancellationToken).ConfigureAwait(false);
            if (read == 0)
                break;
            builder.Append(buffer, 0, read);
        }

        return builder.ToString();
    }

    private sealed class WebFetchTool : IAgentTool
    {
        private const int MaxResponseCharacters = 1_500_000;

        private const string Schema = """
            {"type":"object","properties":{"url":{"type":"string","description":"Absolute http:// or https:// URL to fetch."},"format":{"type":"string","enum":["text","html"],"description":"text strips HTML to readable plain text (default); html returns the raw page."},"max_chars":{"type":"integer","minimum":500,"maximum":20000,"description":"Maximum characters of content to return. Default 8000."}},"required":["url"],"additionalProperties":false}
            """;

        public AgentToolDefinition Definition { get; } = new(
            WebFetchToolName,
            "Fetches a web page or text resource over HTTP(S) and returns its readable text content. Use WebSearch first to find relevant URLs. Output is truncated to max_chars.",
            Schema);

        public async Task<string> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            JsonElement root = ToolArgs.RequireObject(arguments);
            string urlText = ToolArgs.RequiredString(root, "url");
            string format = (ToolArgs.OptionalString(root, "format") ?? "text").Trim().ToLowerInvariant();
            if (format is not ("text" or "html"))
                throw new ArgumentException("format must be 'text' or 'html'.", nameof(arguments));
            int maxChars = ToolArgs.OptionalInt(root, "max_chars", 8_000, 500, 20_000);

            if (!Uri.TryCreate(urlText, UriKind.Absolute, out Uri? uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                throw new ArgumentException("url must be an absolute http:// or https:// URL.", nameof(arguments));
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.TryAddWithoutValidation(
                "User-Agent",
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) LAP-Agent/1.0");
            request.Headers.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml,text/plain,application/json;q=0.9,*/*;q=0.8");

            HttpResponseMessage response;
            try
            {
                response = await Http.SendAsync(
                    request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new IOException("WebFetch timed out.");
            }

            using (response)
            {
                string raw;
                try
                {
                    raw = await ReadLimitedStringAsync(
                        response.Content, MaxResponseCharacters, timeout.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new IOException("WebFetch timed out while reading the response.");
                }

                string contentType = response.Content.Headers.ContentType?.MediaType ?? string.Empty;
                bool isHtml = format == "html"
                    ? false
                    : contentType.Contains("html", StringComparison.OrdinalIgnoreCase) ||
                      raw.TrimStart().StartsWith("<!doctype html", StringComparison.OrdinalIgnoreCase) ||
                      raw.TrimStart().StartsWith("<html", StringComparison.OrdinalIgnoreCase);

                string content = format == "html" ? raw : isHtml ? HtmlToText(raw) : raw;
                bool truncated = content.Length > maxChars;
                if (truncated)
                    content = content[..maxChars];

                return JsonSerializer.Serialize(new
                {
                    url = uri.AbsoluteUri,
                    status = (int)response.StatusCode,
                    contentType,
                    truncated,
                    content
                }, OutputJsonOptions);
            }
        }
    }

    private sealed class WebSearchTool : IAgentTool
    {
        private const string Schema = """
            {"type":"object","properties":{"query":{"type":"string","description":"Search query."},"max_results":{"type":"integer","minimum":1,"maximum":15,"description":"Number of results. Default 8."}},"required":["query"],"additionalProperties":false}
            """;

        public AgentToolDefinition Definition { get; } = new(
            WebSearchToolName,
            "Searches the web (DuckDuckGo HTML endpoint) and returns result titles, URLs and snippets. Use WebFetch on a result URL to read the full page.",
            Schema);

        public async Task<string> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            JsonElement root = ToolArgs.RequireObject(arguments);
            string query = ToolArgs.RequiredString(root, "query");
            if (query.Length > 500)
                throw new ArgumentException("query is too long.", nameof(arguments));
            int maxResults = ToolArgs.OptionalInt(root, "max_results", 8, 1, 15);

            Uri searchUri = new("https://html.duckduckgo.com/html/?q=" + Uri.EscapeDataString(query));
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(25));
            using var request = new HttpRequestMessage(HttpMethod.Get, searchUri);
            request.Headers.TryAddWithoutValidation(
                "User-Agent",
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) LAP-Agent/1.0");
            request.Headers.TryAddWithoutValidation("Accept", "text/html");

            string html;
            try
            {
                using HttpResponseMessage response = await Http.SendAsync(
                    request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                    throw new IOException($"WebSearch returned HTTP {(int)response.StatusCode}.");
                html = await ReadLimitedStringAsync(
                    response.Content, 1_500_000, timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new IOException("WebSearch timed out.");
            }

            MatchCollection links = DuckDuckGoResultRegex.Matches(html);
            MatchCollection snippets = DuckDuckGoSnippetRegex.Matches(html);
            var results = new List<object>();
            for (int index = 0; index < links.Count && results.Count < maxResults; index++)
            {
                Match link = links[index];
                string href = WebUtility.HtmlDecode(link.Groups[1].Value);
                Match uddg = UddgRegex.Match(href);
                if (uddg.Success)
                    href = Uri.UnescapeDataString(uddg.Groups[1].Value);
                else if (href.StartsWith("//", StringComparison.Ordinal))
                    href = "https:" + href;

                string title = StripTags(link.Groups[2].Value);
                string snippet = index < snippets.Count
                    ? StripTags(snippets[index].Groups[1].Value)
                    : string.Empty;

                if (title.Length == 0 && href.Length == 0)
                    continue;

                results.Add(new { title, url = href, snippet });
            }

            return JsonSerializer.Serialize(new
            {
                query,
                results,
                note = results.Count == 0 ? "No results were parsed from the search page." : null
            }, OutputJsonOptions);
        }
    }

    // ------------------------------------------------------------------
    // ApplyPatch / MultiEdit
    // ------------------------------------------------------------------

    private static readonly Regex PatchHunkRegex = new(
        "^@@ -(\\d+)(?:,(\\d+))? \\+(\\d+)(?:,(\\d+))? @@",
        RegexOptions.Compiled, TimeSpan.FromSeconds(2));

    private sealed record PatchHunk(int OldStart, int NewStart, string[] OldLines, string[] NewLines);
    private sealed record PatchFile(string OldPath, string NewPath, IReadOnlyList<PatchHunk> Hunks);

    private sealed class ApplyPatchTool(FileSystemTools.SafeFileSystem fileSystem) : IAgentTool
    {
        private const string Schema = """
            {"type":"object","properties":{"patch":{"type":"string","description":"Unified diff text with ---/+++ file headers and @@ hunks. Paths are relative to the primary allowed root and may use a/ and b/ prefixes. Multiple files are allowed. Creating a new file is supported when the old header is /dev/null."}},"required":["patch"],"additionalProperties":false}
            """;

        public AgentToolDefinition Definition { get; } = new(
            ApplyPatchToolName,
            "Applies a unified diff patch to one or more text files inside the allowed roots. Generates the patch from the exact current file content (ReadFile first). Each modified file is written atomically with a backup. Deleting files is not supported here; use DeleteFile.",
            Schema);

        public async Task<string> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            JsonElement root = ToolArgs.RequireObject(arguments);
            string patch = ToolArgs.RequiredString(root, "patch");
            if (patch.Length > 512_000)
                throw new ArgumentException("patch is too large.", nameof(arguments));

            List<PatchFile> files = ParseUnifiedDiff(patch);
            if (files.Count == 0)
                throw new ArgumentException("No unified diff file sections (---/+++) were found in the patch.", nameof(arguments));

            var results = new List<object>();
            foreach (PatchFile file in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (file.NewPath == "/dev/null")
                    throw new ArgumentException("Deleting files with a patch is not supported; use DeleteFile.", nameof(arguments));
                if (Path.IsPathRooted(file.NewPath) || file.NewPath.Contains(':', StringComparison.Ordinal))
                    throw new ArgumentException($"Patch paths must be relative: '{file.NewPath}'.", nameof(arguments));

                bool isNewFile = file.OldPath == "/dev/null";
                FileSystemTools.ResolvedPath target;
                string originalText;
                if (isNewFile)
                {
                    target = fileSystem.ResolvePath(file.NewPath, allowMissingLeaf: true);
                    if (File.Exists(target.FullPath) || Directory.Exists(target.FullPath))
                        throw new IOException($"File already exists: '{target.FullPath}'.");
                    string parent = Path.GetDirectoryName(target.FullPath)
                        ?? throw new UnauthorizedAccessException("Target must be a file inside an allowed directory.");
                    fileSystem.ResolveExistingDirectory(parent);
                    originalText = string.Empty;
                }
                else
                {
                    target = fileSystem.ResolveExistingFile(file.NewPath);
                    byte[] originalBytes = await fileSystem.ReadFileBytesAsync(
                        target, fileSystem.Options.MaxWriteFileBytes, cancellationToken).ConfigureAwait(false);
                    originalText = FileSystemTools.SafeFileSystem.DecodeText(originalBytes, target.FullPath);
                }

                string updatedText = ApplyHunks(originalText, file.Hunks, target.FullPath, isNewFile);
                byte[] newBytes = FileSystemTools.SafeFileSystem.EncodeText(updatedText, fileSystem.Options.MaxWriteFileBytes);

                string? backupPath = null;
                if (isNewFile)
                {
                    await WriteNewFileAsync(target, newBytes, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    backupPath = await WriteExistingFileAsync(target, newBytes, cancellationToken).ConfigureAwait(false);
                }

                results.Add(new
                {
                    path = target.FullPath,
                    created = isNewFile,
                    updated = true,
                    hunks = file.Hunks.Count,
                    backupPath
                });
            }

            return JsonSerializer.Serialize(new { files = results }, OutputJsonOptions);
        }

        private async Task WriteNewFileAsync(FileSystemTools.ResolvedPath target, byte[] bytes, CancellationToken cancellationToken)
        {
            string temporaryPath = FileSystemTools.SafeFileSystem.CreateTemporaryPath(target.FullPath);
            try
            {
                await fileSystem.WriteTemporaryFileAsync(temporaryPath, bytes, cancellationToken).ConfigureAwait(false);
                fileSystem.EnsurePathIsSafe(target.FullPath, allowMissingLeaf: true);
                File.Move(temporaryPath, target.FullPath);
                fileSystem.EnsurePathIsSafe(target.FullPath, allowMissingLeaf: false);
            }
            finally
            {
                FileSystemTools.SafeFileSystem.TryDeleteTemporaryFile(temporaryPath);
            }
        }

        private async Task<string> WriteExistingFileAsync(FileSystemTools.ResolvedPath target, byte[] bytes, CancellationToken cancellationToken)
        {
            string parent = Path.GetDirectoryName(target.FullPath)
                ?? throw new UnauthorizedAccessException("Target must be a file inside an allowed directory.");
            fileSystem.ResolveExistingDirectory(parent);
            string temporaryPath = FileSystemTools.SafeFileSystem.CreateTemporaryPath(target.FullPath);
            string backupPath = FileSystemTools.SafeFileSystem.CreateBackupPath(target.FullPath);
            try
            {
                await fileSystem.WriteTemporaryFileAsync(temporaryPath, bytes, cancellationToken).ConfigureAwait(false);
                fileSystem.EnsurePathIsSafe(target.FullPath, allowMissingLeaf: false);
                fileSystem.EnsurePathIsSafe(backupPath, allowMissingLeaf: true);
                File.Replace(temporaryPath, target.FullPath, backupPath, ignoreMetadataErrors: true);
                fileSystem.EnsurePathIsSafe(target.FullPath, allowMissingLeaf: false);
                return backupPath;
            }
            finally
            {
                FileSystemTools.SafeFileSystem.TryDeleteTemporaryFile(temporaryPath);
            }
        }

        private static List<PatchFile> ParseUnifiedDiff(string patch)
        {
            string[] lines = patch.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            var files = new List<PatchFile>();
            int index = 0;
            while (index < lines.Length)
            {
                if (!lines[index].StartsWith("--- ", StringComparison.Ordinal))
                {
                    index++;
                    continue;
                }

                string oldPath = ParseHeaderPath(lines[index][4..]);
                if (index + 1 >= lines.Length ||
                    !lines[index + 1].StartsWith("+++ ", StringComparison.Ordinal))
                {
                    throw new ArgumentException("Invalid patch: '---' must be followed by '+++'.");
                }

                string newPath = ParseHeaderPath(lines[index + 1][4..]);
                index += 2;
                var hunks = new List<PatchHunk>();
                while (index < lines.Length && lines[index].StartsWith("@@", StringComparison.Ordinal))
                {
                    Match header = PatchHunkRegex.Match(lines[index]);
                    if (!header.Success)
                        throw new ArgumentException($"Invalid patch hunk header: '{lines[index]}'.");
                    int oldStart = int.Parse(header.Groups[1].Value, CultureInfo.InvariantCulture);
                    int oldCount = header.Groups[2].Success
                        ? int.Parse(header.Groups[2].Value, CultureInfo.InvariantCulture)
                        : 1;
                    int newStart = int.Parse(header.Groups[3].Value, CultureInfo.InvariantCulture);
                    int newCount = header.Groups[4].Success
                        ? int.Parse(header.Groups[4].Value, CultureInfo.InvariantCulture)
                        : 1;
                    index++;

                    var oldLines = new List<string>();
                    var newLines = new List<string>();
                    while (index < lines.Length)
                    {
                        string line = lines[index];
                        if (line.StartsWith("@@", StringComparison.Ordinal) ||
                            line.StartsWith("--- ", StringComparison.Ordinal))
                        {
                            break;
                        }

                        if (line.StartsWith('\\'))
                        {
                            index++;
                            continue;
                        }

                        if (line.Length == 0)
                        {
                            // Некоторые редакторы убирают ведущий пробел у пустых строк контекста.
                            if (oldLines.Count >= oldCount && newLines.Count >= newCount)
                                break;
                            oldLines.Add(string.Empty);
                            newLines.Add(string.Empty);
                            index++;
                            continue;
                        }

                        char prefix = line[0];
                        string content = line[1..];
                        if (prefix == ' ')
                        {
                            oldLines.Add(content);
                            newLines.Add(content);
                        }
                        else if (prefix == '-')
                        {
                            oldLines.Add(content);
                        }
                        else if (prefix == '+')
                        {
                            newLines.Add(content);
                        }
                        else
                        {
                            break;
                        }

                        index++;
                    }

                    if (oldLines.Count != oldCount || newLines.Count != newCount)
                    {
                        throw new ArgumentException(
                            $"Patch hunk line count mismatch: header says -{oldCount}/+{newCount}, body has -{oldLines.Count}/+{newLines.Count}.");
                    }

                    hunks.Add(new PatchHunk(oldStart, newStart, oldLines.ToArray(), newLines.ToArray()));
                }

                if (hunks.Count == 0)
                    throw new ArgumentException($"Patch section for '{newPath}' has no hunks.");
                files.Add(new PatchFile(oldPath, newPath, hunks));
            }

            return files;
        }

        private static string ParseHeaderPath(string raw)
        {
            string value = raw.Trim();
            int tab = value.IndexOf('\t');
            if (tab >= 0)
                value = value[..tab].Trim();
            if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
                value = value[1..^1];
            if (value == "/dev/null")
                return value;
            if (value.StartsWith("a/", StringComparison.Ordinal) ||
                value.StartsWith("b/", StringComparison.Ordinal))
            {
                value = value[2..];
            }

            return value.Replace('\\', '/');
        }

        private static string ApplyHunks(string originalText, IReadOnlyList<PatchHunk> hunks, string path, bool isNewFile)
        {
            string normalized = originalText.Replace("\r\n", "\n").Replace('\r', '\n');
            bool endsWithNewline = normalized.EndsWith('\n');
            var lines = new List<string>();
            if (normalized.Length > 0)
            {
                lines.AddRange(normalized.Split('\n'));
                if (endsWithNewline && lines.Count > 0)
                    lines.RemoveAt(lines.Count - 1);
            }

            int offset = 0;
            foreach (PatchHunk hunk in hunks)
            {
                int expected = hunk.OldStart <= 0 ? 0 : hunk.OldStart - 1 + offset;
                int index = expected;
                if (!MatchesAt(lines, index, hunk.OldLines))
                {
                    index = FindBlock(lines, hunk.OldLines);
                    if (index < 0)
                    {
                        throw new ArgumentException(
                            $"Patch hunk does not match '{path}'. Read the file again and regenerate the patch from the exact current content.");
                    }
                }

                lines.RemoveRange(index, hunk.OldLines.Length);
                lines.InsertRange(index, hunk.NewLines);
                offset += hunk.NewLines.Length - hunk.OldLines.Length;
            }

            string result = string.Join('\n', lines);
            if (lines.Count > 0 && (endsWithNewline || isNewFile))
                result += "\n";
            return result;
        }

        private static bool MatchesAt(IReadOnlyList<string> lines, int index, IReadOnlyList<string> block)
        {
            if (index < 0 || index + block.Count > lines.Count)
                return false;
            for (int i = 0; i < block.Count; i++)
            {
                if (!string.Equals(lines[index + i], block[i], StringComparison.Ordinal))
                    return false;
            }

            return true;
        }

        private static int FindBlock(IReadOnlyList<string> lines, IReadOnlyList<string> block)
        {
            if (block.Count == 0)
                return -1;
            for (int index = 0; index + block.Count <= lines.Count; index++)
            {
                if (MatchesAt(lines, index, block))
                    return index;
            }

            return -1;
        }
    }

    private sealed class MultiEditTool(FileSystemTools.SafeFileSystem fileSystem) : IAgentTool
    {
        private const string Schema = """
            {"type":"object","properties":{"path":{"type":"string"},"edits":{"type":"array","minItems":1,"maxItems":100,"items":{"type":"object","properties":{"old_text":{"type":"string","description":"Exact existing text to replace, including whitespace. Must occur exactly once at the time of this edit."},"new_text":{"type":"string","description":"Replacement text for old_text. May be empty to delete old_text."}},"required":["old_text","new_text"],"additionalProperties":false},"description":"Sequential exact replacements applied to the file in order. Each old_text must match exactly once."}},"required":["path","edits"],"additionalProperties":false}
            """;

        public AgentToolDefinition Definition { get; } = new(
            MultiEditToolName,
            "Applies several exact text replacements to one existing file inside an allowed root in a single call. Edits run sequentially; each old_text must match exactly once in the current text. Writes atomically with a backup.",
            Schema);

        public async Task<string> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            JsonElement root = ToolArgs.RequireObject(arguments);
            string path = ToolArgs.RequiredString(root, "path");
            if (!root.TryGetProperty("edits", out JsonElement edits) || edits.ValueKind != JsonValueKind.Array)
                throw new ArgumentException("edits must be an array of {old_text, new_text}.", nameof(arguments));

            int editCount = edits.GetArrayLength();
            if (editCount is < 1 or > 100)
                throw new ArgumentException("edits must contain between 1 and 100 items.", nameof(arguments));

            FileSystemTools.ResolvedPath target = fileSystem.ResolveExistingFile(path);
            byte[] originalBytes = await fileSystem.ReadFileBytesAsync(
                target, fileSystem.Options.MaxWriteFileBytes, cancellationToken).ConfigureAwait(false);
            string text = FileSystemTools.SafeFileSystem.DecodeText(originalBytes, target.FullPath);

            int applied = 0;
            foreach (JsonElement edit in edits.EnumerateArray())
            {
                if (edit.ValueKind != JsonValueKind.Object)
                    throw new ArgumentException($"Edit #{applied + 1} must be an object.", nameof(arguments));
                string oldText = ToolArgs.RequiredString(edit, "old_text");
                string newText = ToolArgs.RequiredString(edit, "new_text", allowEmpty: true);
                int first = text.IndexOf(oldText, StringComparison.Ordinal);
                if (first < 0)
                    throw new ArgumentException($"Edit #{applied + 1}: old_text was not found in the file. ReadFile again and copy the exact text.");
                int second = text.IndexOf(oldText, first + oldText.Length, StringComparison.Ordinal);
                if (second >= 0)
                    throw new ArgumentException($"Edit #{applied + 1}: old_text matches more than once. Include more surrounding text.");
                text = text[..first] + newText + text[(first + oldText.Length)..];
                applied++;
            }

            byte[] newBytes = FileSystemTools.SafeFileSystem.EncodeText(text, fileSystem.Options.MaxWriteFileBytes);
            string parent = Path.GetDirectoryName(target.FullPath)
                ?? throw new UnauthorizedAccessException("Target must be a file inside an allowed directory.");
            fileSystem.ResolveExistingDirectory(parent);
            string temporaryPath = FileSystemTools.SafeFileSystem.CreateTemporaryPath(target.FullPath);
            string backupPath = FileSystemTools.SafeFileSystem.CreateBackupPath(target.FullPath);
            try
            {
                await fileSystem.WriteTemporaryFileAsync(temporaryPath, newBytes, cancellationToken).ConfigureAwait(false);
                fileSystem.EnsurePathIsSafe(target.FullPath, allowMissingLeaf: false);
                fileSystem.EnsurePathIsSafe(backupPath, allowMissingLeaf: true);
                File.Replace(temporaryPath, target.FullPath, backupPath, ignoreMetadataErrors: true);
                fileSystem.EnsurePathIsSafe(target.FullPath, allowMissingLeaf: false);

                return JsonSerializer.Serialize(new
                {
                    path = target.FullPath,
                    updated = true,
                    edits = applied,
                    sha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(newBytes)),
                    backupPath
                }, OutputJsonOptions);
            }
            finally
            {
                FileSystemTools.SafeFileSystem.TryDeleteTemporaryFile(temporaryPath);
            }
        }
    }

    // ------------------------------------------------------------------
    // Grep / Glob
    // ------------------------------------------------------------------

    private static readonly HashSet<string> SkippedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", "node_modules", "bin", "obj", ".vs", ".idea", "dist", "build", ".next", "__pycache__", "venv", ".venv"
    };

    private sealed record GrepMatch(string File, int Line, string Text);
    private sealed record GlobFile(string Path);

    private sealed class GrepTool(FileSystemTools.SafeFileSystem fileSystem) : IAgentTool
    {
        private const string Schema = """
            {"type":"object","properties":{"pattern":{"type":"string","description":"Regular expression (default) or literal text when regex=false."},"path":{"type":"string","description":"Directory to search inside an allowed root. Omit to search the primary root."},"include":{"type":"string","description":"Optional file name glob filter, for example *.cs or *.ts,*.tsx or *.{ts,tsx}."},"regex":{"type":"boolean","description":"Interpret pattern as a regular expression. Default true."},"case_sensitive":{"type":"boolean","description":"Case-sensitive search. Default false."},"max_results":{"type":"integer","minimum":1,"maximum":200,"description":"Maximum matches to return. Default 50."}},"required":["pattern"],"additionalProperties":false}
            """;

        public AgentToolDefinition Definition { get; } = new(
            GrepToolName,
            "Searches text files inside an allowed directory for lines matching a pattern (regular expression by default) and returns file path, line number and text. Skips binary files, symbolic links and common build/vendor folders. Results are bounded.",
            Schema);

        public async Task<string> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            JsonElement root = ToolArgs.RequireObject(arguments);
            string pattern = ToolArgs.RequiredString(root, "pattern");
            if (pattern.Length > 1_000)
                throw new ArgumentException("pattern is too long.", nameof(arguments));
            string? include = ToolArgs.OptionalString(root, "include");
            bool useRegex = ToolArgs.OptionalBoolean(root, "regex") ?? true;
            bool caseSensitive = ToolArgs.OptionalBoolean(root, "case_sensitive") ?? false;
            int maxResults = ToolArgs.OptionalInt(root, "max_results", 50, 1, 200);

            FileSystemTools.ResolvedPath start = fileSystem.ResolveDirectory(ToolArgs.OptionalString(root, "path"));
            Regex expression;
            try
            {
                expression = new Regex(
                    useRegex ? pattern : Regex.Escape(pattern),
                    RegexOptions.Multiline | RegexOptions.CultureInvariant |
                    (caseSensitive ? RegexOptions.None : RegexOptions.IgnoreCase),
                    TimeSpan.FromSeconds(2));
            }
            catch (ArgumentException exception)
            {
                throw new ArgumentException("Invalid regular expression: " + exception.Message, nameof(arguments));
            }

            Regex? includeFilter = string.IsNullOrWhiteSpace(include) ? null : BuildIncludeFilter(include!);
            var matches = new List<GrepMatch>();
            var pending = new Stack<(string Path, int Depth)>();
            pending.Push((start.FullPath, 0));
            int filesScanned = 0;
            int skippedFiles = 0;
            long bytesScanned = 0;
            bool truncated = false;

            while (pending.Count > 0 && !truncated)
            {
                cancellationToken.ThrowIfCancellationRequested();
                (string directory, int depth) = pending.Pop();
                if (depth > 0 && SkippedDirectories.Contains(Path.GetFileName(directory)))
                    continue;
                if (depth > 10)
                {
                    truncated = true;
                    break;
                }

                fileSystem.ResolveExistingDirectory(directory);
                IEnumerable<string> children;
                try
                {
                    children = Directory.EnumerateFileSystemEntries(directory).ToArray();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    continue;
                }

                foreach (string child in children)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    FileAttributes attributes;
                    try
                    {
                        attributes = File.GetAttributes(child);
                        if (FileSystemTools.SafeFileSystem.IsReparsePoint(child, attributes))
                            continue;
                    }
                    catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                    {
                        continue;
                    }

                    if ((attributes & FileAttributes.Directory) != 0)
                    {
                        pending.Push((child, depth + 1));
                        continue;
                    }

                    string relativePath = Path.GetRelativePath(start.FullPath, child).Replace('\\', '/');
                    if (includeFilter is not null && !includeFilter.IsMatch(relativePath))
                        continue;

                    filesScanned++;
                    FileInfo info;
                    try
                    {
                        info = new FileInfo(child);
                        if (info.Length > fileSystem.Options.MaxSearchFileBytes ||
                            bytesScanned + info.Length > fileSystem.Options.MaxSearchTotalBytes)
                        {
                            skippedFiles++;
                            continue;
                        }
                    }
                    catch (IOException)
                    {
                        skippedFiles++;
                        continue;
                    }

                    string text;
                    try
                    {
                        byte[] bytes = await fileSystem.ReadFileBytesAsync(
                            new FileSystemTools.ResolvedPath(child, start.Root),
                            fileSystem.Options.MaxSearchFileBytes,
                            cancellationToken).ConfigureAwait(false);
                        if (bytesScanned + bytes.Length > fileSystem.Options.MaxSearchTotalBytes)
                        {
                            truncated = true;
                            break;
                        }
                        bytesScanned += bytes.Length;
                        text = FileSystemTools.SafeFileSystem.DecodeText(bytes, child);
                    }
                    catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
                    {
                        skippedFiles++;
                        continue;
                    }

                    string[] lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
                    for (int lineIndex = 0; lineIndex < lines.Length; lineIndex++)
                    {
                        if (!expression.IsMatch(lines[lineIndex]))
                            continue;
                        string lineText = lines[lineIndex].Trim();
                        if (lineText.Length > 300)
                            lineText = lineText[..300] + "…";
                        matches.Add(new GrepMatch(relativePath, lineIndex + 1, lineText));
                        if (matches.Count >= maxResults)
                        {
                            truncated = true;
                            break;
                        }
                    }

                    if (truncated)
                        break;
                }
            }

            return JsonSerializer.Serialize(new
            {
                root = start.FullPath,
                pattern,
                matches,
                filesScanned,
                skippedFiles,
                truncated
            }, OutputJsonOptions);
        }

        private static Regex BuildIncludeFilter(string include)
        {
            string[] patterns = include
                .Split(new[] { ',', '|' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var parts = new List<string>();
            foreach (string raw in patterns)
            {
                foreach (string expanded in ExpandBraces(raw.Trim()))
                    parts.Add(GlobToRegexPattern(expanded, matchPath: false));
            }

            if (parts.Count == 0)
                return new Regex(".*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));

            return new Regex(
                string.Join("|", parts),
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
                TimeSpan.FromSeconds(2));
        }
    }

    private sealed class GlobTool(FileSystemTools.SafeFileSystem fileSystem) : IAgentTool
    {
        private const string Schema = """
            {"type":"object","properties":{"pattern":{"type":"string","description":"Glob pattern relative to path, for example **/*.cs or src/**/*.ts."},"path":{"type":"string","description":"Directory to search inside an allowed root. Omit to search the primary root."},"max_results":{"type":"integer","minimum":1,"maximum":500,"description":"Maximum files to return. Default 100."}},"required":["pattern"],"additionalProperties":false}
            """;

        public AgentToolDefinition Definition { get; } = new(
            GlobToolName,
            "Finds files by glob pattern (supports *, ?, **, and {a,b}) inside an allowed directory and returns matching paths relative to that directory. Skips symbolic links and common build/vendor folders.",
            Schema);

        public Task<string> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            JsonElement root = ToolArgs.RequireObject(arguments);
            string pattern = ToolArgs.RequiredString(root, "pattern");
            if (pattern.Length > 500)
                throw new ArgumentException("pattern is too long.", nameof(arguments));
            int maxResults = ToolArgs.OptionalInt(root, "max_results", 100, 1, 500);
            FileSystemTools.ResolvedPath start = fileSystem.ResolveDirectory(ToolArgs.OptionalString(root, "path"));

            string normalizedPattern = pattern.Replace('\\', '/').TrimStart('/');
            bool matchAnywhere = !normalizedPattern.Contains('/');
            Regex filter = new(
                matchAnywhere ? GlobToRegexPattern(normalizedPattern, matchPath: false)
                              : GlobToRegexPattern(normalizedPattern, matchPath: true),
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
                TimeSpan.FromSeconds(2));

            var files = new List<string>();
            var pending = new Stack<(string Path, int Depth)>();
            pending.Push((start.FullPath, 0));
            int scanned = 0;
            bool truncated = false;

            while (pending.Count > 0 && !truncated)
            {
                cancellationToken.ThrowIfCancellationRequested();
                (string directory, int depth) = pending.Pop();
                if (depth > 0 && SkippedDirectories.Contains(Path.GetFileName(directory)))
                    continue;
                if (depth > 16 || scanned > 50_000)
                {
                    truncated = true;
                    break;
                }

                IEnumerable<string> children;
                try
                {
                    children = Directory.EnumerateFileSystemEntries(directory).ToArray();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    continue;
                }

                foreach (string child in children)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    scanned++;
                    FileAttributes attributes;
                    try
                    {
                        attributes = File.GetAttributes(child);
                        if (FileSystemTools.SafeFileSystem.IsReparsePoint(child, attributes))
                            continue;
                    }
                    catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                    {
                        continue;
                    }

                    if ((attributes & FileAttributes.Directory) != 0)
                    {
                        pending.Push((child, depth + 1));
                        continue;
                    }

                    string relativePath = Path.GetRelativePath(start.FullPath, child).Replace('\\', '/');
                    string candidate = matchAnywhere ? Path.GetFileName(relativePath) : relativePath;
                    if (!filter.IsMatch(candidate))
                        continue;

                    files.Add(relativePath);
                    if (files.Count >= maxResults)
                    {
                        truncated = true;
                        break;
                    }
                }
            }

            files.Sort(StringComparer.OrdinalIgnoreCase);
            return Task.FromResult(JsonSerializer.Serialize(new
            {
                root = start.FullPath,
                pattern,
                files = files.Select(path => new GlobFile(path)),
                truncated
            }, OutputJsonOptions));
        }
    }

    private static IEnumerable<string> ExpandBraces(string pattern)
    {
        int open = pattern.IndexOf('{');
        if (open < 0)
        {
            yield return pattern;
            yield break;
        }

        int close = pattern.IndexOf('}', open + 1);
        if (close < 0)
        {
            yield return pattern;
            yield break;
        }

        string prefix = pattern[..open];
        string suffix = pattern[(close + 1)..];
        foreach (string option in pattern[(open + 1)..close].Split(','))
        {
            foreach (string expanded in ExpandBraces(prefix + option.Trim() + suffix))
                yield return expanded;
        }
    }

    private static string GlobToRegexPattern(string glob, bool matchPath)
    {
        var builder = new StringBuilder();
        builder.Append('^');
        int index = 0;
        while (index < glob.Length)
        {
            char current = glob[index];
            if (current == '{')
            {
                int close = glob.IndexOf('}', index + 1);
                if (close > index)
                {
                    string[] options = glob[(index + 1)..close].Split(',');
                    builder.Append("(?:");
                    builder.Append(string.Join("|", options.Select(option => Regex.Escape(option.Trim()))));
                    builder.Append(')');
                    index = close + 1;
                    continue;
                }
            }

            if (current == '*')
            {
                bool doubleStar = index + 1 < glob.Length && glob[index + 1] == '*';
                if (doubleStar)
                {
                    index += 2;
                    if (index < glob.Length && glob[index] == '/')
                    {
                        index++;
                        builder.Append("(?:.*/)?");
                    }
                    else
                    {
                        builder.Append(".*");
                    }

                    continue;
                }

                builder.Append("[^/]*");
                index++;
                continue;
            }

            if (current == '?')
            {
                builder.Append("[^/]");
                index++;
                continue;
            }

            builder.Append(Regex.Escape(current.ToString()));
            index++;
        }

        if (!matchPath)
            builder.Insert(1, "(?:.*/)?");
        builder.Append('$');
        return builder.ToString();
    }

    // ------------------------------------------------------------------
    // TodoWrite / TodoRead / AskUser
    // ------------------------------------------------------------------

    private static readonly HashSet<string> TodoStatuses = new(StringComparer.OrdinalIgnoreCase)
    {
        "pending", "in_progress", "completed"
    };

    private static readonly HashSet<string> TodoPriorities = new(StringComparer.OrdinalIgnoreCase)
    {
        "low", "medium", "high"
    };

    private sealed class TodoWriteTool(AgentTodoStore store) : IAgentTool
    {
        private const string Schema = """
            {"type":"object","properties":{"todos":{"type":"array","maxItems":100,"items":{"type":"object","properties":{"content":{"type":"string","description":"Task description."},"status":{"type":"string","enum":["pending","in_progress","completed"]},"priority":{"type":"string","enum":["low","medium","high"]}},"required":["content","status"],"additionalProperties":false}}},"required":["todos"],"additionalProperties":false}
            """;

        public AgentToolDefinition Definition { get; } = new(
            TodoWriteToolName,
            "Replaces the session task list with the given todos. Use it to plan multi-step work and keep progress visible: mark exactly one item in_progress, mark items completed as soon as they are done.",
            Schema);

        public Task<string> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            JsonElement root = ToolArgs.RequireObject(arguments);
            if (!root.TryGetProperty("todos", out JsonElement todos) || todos.ValueKind != JsonValueKind.Array)
                throw new ArgumentException("todos must be an array.", nameof(arguments));
            if (todos.GetArrayLength() > 100)
                throw new ArgumentException("todos cannot contain more than 100 items.", nameof(arguments));

            var items = new List<AgentTodoItem>();
            foreach (JsonElement entry in todos.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object)
                    throw new ArgumentException("Each todo must be an object.", nameof(arguments));
                string content = ToolArgs.RequiredString(entry, "content");
                if (content.Length > 2_000)
                    throw new ArgumentException("Todo content is too long.", nameof(arguments));
                string status = ToolArgs.RequiredString(entry, "status").Trim().ToLowerInvariant();
                if (!TodoStatuses.Contains(status))
                    throw new ArgumentException("Todo status must be pending, in_progress, or completed.", nameof(arguments));
                string? priority = ToolArgs.OptionalString(entry, "priority");
                if (priority is not null)
                {
                    priority = priority.Trim().ToLowerInvariant();
                    if (!TodoPriorities.Contains(priority))
                        throw new ArgumentException("Todo priority must be low, medium, or high.", nameof(arguments));
                }

                items.Add(new AgentTodoItem(content, status, priority));
            }

            IReadOnlyList<AgentTodoItem> saved = store.Replace(items);
            return Task.FromResult(JsonSerializer.Serialize(new { todos = saved }, OutputJsonOptions));
        }
    }

    private sealed class TodoReadTool(AgentTodoStore store) : IAgentTool
    {
        private const string Schema = """
            {"type":"object","properties":{},"additionalProperties":false}
            """;

        public AgentToolDefinition Definition { get; } = new(
            TodoReadToolName,
            "Returns the current session task list created by TodoWrite.",
            Schema);

        public Task<string> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ToolArgs.RequireObject(arguments);
            return Task.FromResult(JsonSerializer.Serialize(new { todos = store.Get() }, OutputJsonOptions));
        }
    }

    private sealed class AskUserTool(IAgentUserQuestionService questionService) : IAgentTool
    {
        private const string Schema = """
            {"type":"object","properties":{"question":{"type":"string","description":"Question to show to the user."}},"required":["question"],"additionalProperties":false}
            """;

        public AgentToolDefinition Definition { get; } = new(
            AskUserToolName,
            "Asks the user a question and returns the typed answer. Use only when the task is ambiguous or a decision from the user is required.",
            Schema);

        public async Task<string> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            JsonElement root = ToolArgs.RequireObject(arguments);
            string question = ToolArgs.RequiredString(root, "question");
            if (question.Length > 4_000)
                throw new ArgumentException("question is too long.", nameof(arguments));

            string? answer = await questionService.AskAsync(question, cancellationToken).ConfigureAwait(false);
            return JsonSerializer.Serialize(new
            {
                answered = answer is not null,
                answer = answer ?? string.Empty
            }, OutputJsonOptions);
        }
    }

    private static class ToolArgs
    {
        public static JsonElement RequireObject(JsonElement arguments)
        {
            if (arguments.ValueKind != JsonValueKind.Object)
                throw new ArgumentException("Tool arguments must be a JSON object.", nameof(arguments));
            return arguments;
        }

        public static string RequiredString(JsonElement arguments, string propertyName, bool allowEmpty = false)
        {
            if (!arguments.TryGetProperty(propertyName, out JsonElement value) ||
                value.ValueKind != JsonValueKind.String)
            {
                throw new ArgumentException($"Missing string argument '{propertyName}'.", nameof(arguments));
            }

            string? result = value.GetString();
            if (result is null || (!allowEmpty && string.IsNullOrWhiteSpace(result)))
                throw new ArgumentException($"Argument '{propertyName}' cannot be empty.", nameof(arguments));
            return result;
        }

        public static string? OptionalString(JsonElement arguments, string propertyName)
        {
            if (!arguments.TryGetProperty(propertyName, out JsonElement value) ||
                value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            {
                return null;
            }

            if (value.ValueKind != JsonValueKind.String)
                throw new ArgumentException($"Argument '{propertyName}' must be a string.", nameof(arguments));
            return value.GetString();
        }

        public static bool? OptionalBoolean(JsonElement arguments, string propertyName)
        {
            if (!arguments.TryGetProperty(propertyName, out JsonElement value) ||
                value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            {
                return null;
            }

            return value.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => throw new ArgumentException($"Argument '{propertyName}' must be a boolean.", nameof(arguments))
            };
        }

        public static int OptionalInt(JsonElement arguments, string propertyName, int defaultValue, int minimum, int maximum)
        {
            if (!arguments.TryGetProperty(propertyName, out JsonElement value) ||
                value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            {
                return defaultValue;
            }

            if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out int result))
                throw new ArgumentException($"Argument '{propertyName}' must be an integer.", nameof(arguments));
            if (result < minimum || result > maximum)
                throw new ArgumentException($"Argument '{propertyName}' must be between {minimum} and {maximum}.", nameof(arguments));
            return result;
        }
    }
}

/// <summary>
/// Политика разрешений для расширенных инструментов: имена из ExtendedTools разрешены,
/// остальные инструменты проверяются базовой политикой (PowerShell и файловые ограничения сохраняются).
/// </summary>
public sealed class ExtendedToolPermissionPolicy : IAgentPermissionPolicy, IAgentToolCallPermissionPolicy
{
    private readonly IAgentPermissionPolicy _basePolicy;
    private readonly HashSet<string> _allowedNames;

    public ExtendedToolPermissionPolicy(IAgentPermissionPolicy basePolicy)
    {
        _basePolicy = basePolicy ?? throw new ArgumentNullException(nameof(basePolicy));
        _allowedNames = new HashSet<string>(ExtendedTools.AllToolNames, StringComparer.OrdinalIgnoreCase);
    }

    public AgentToolPermission GetPermission(string toolName)
    {
        if (!string.IsNullOrWhiteSpace(toolName) && _allowedNames.Contains(toolName))
            return AgentToolPermission.Allow;
        return _basePolicy.GetPermission(toolName);
    }

    public AgentToolPermission GetPermission(AgentToolDefinition tool, AgentToolCall call)
    {
        ArgumentNullException.ThrowIfNull(tool);
        ArgumentNullException.ThrowIfNull(call);
        if (_allowedNames.Contains(tool.Name))
            return AgentToolPermission.Allow;
        return _basePolicy is IAgentToolCallPermissionPolicy callPolicy
            ? callPolicy.GetPermission(tool, call)
            : _basePolicy.GetPermission(tool.Name);
    }
}
