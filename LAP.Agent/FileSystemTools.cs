using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.IO;

namespace LAP.Agent;

/// <summary>
/// Host-owned filesystem boundary and resource limits for FileSystemTools.
/// Allowed roots are normalized and fixed when this options object is created;
/// the first root is the primary root used to resolve relative paths.
/// </summary>
public sealed class FileSystemToolOptions
{
    public FileSystemToolOptions(
        IEnumerable<string> allowedRootDirectories,
        int maxReadFileBytes = 256 * 1024,
        int maxWriteFileBytes = 1024 * 1024,
        int maxListEntries = 100,
        int maxSearchDepth = 4,
        int maxSearchResults = 100,
        int maxSearchEntries = 2_000,
        int maxSearchFiles = 500,
        int maxSearchFileBytes = 128 * 1024,
        long maxSearchTotalBytes = 8 * 1024 * 1024,
        int maxToolOutputCharacters = 12_000)
    {
        ArgumentNullException.ThrowIfNull(allowedRootDirectories);

        AllowedRootDirectories = Array.AsReadOnly(
            FileSystemTools.NormalizeAllowedRoots(allowedRootDirectories).ToArray());

        ValidateRange(maxReadFileBytes, 1, 1024 * 1024, nameof(maxReadFileBytes));
        ValidateRange(maxWriteFileBytes, 1, 4 * 1024 * 1024, nameof(maxWriteFileBytes));
        ValidateRange(maxListEntries, 1, 500, nameof(maxListEntries));
        ValidateRange(maxSearchDepth, 0, 16, nameof(maxSearchDepth));
        ValidateRange(maxSearchResults, 1, 500, nameof(maxSearchResults));
        ValidateRange(maxSearchEntries, 1, 50_000, nameof(maxSearchEntries));
        ValidateRange(maxSearchFiles, 1, 10_000, nameof(maxSearchFiles));
        ValidateRange(maxSearchFileBytes, 1, 4 * 1024 * 1024, nameof(maxSearchFileBytes));
        if (maxSearchTotalBytes is < 1 or > 128L * 1024 * 1024)
            throw new ArgumentOutOfRangeException(nameof(maxSearchTotalBytes));
        ValidateRange(maxToolOutputCharacters, 512, 15_000, nameof(maxToolOutputCharacters));

        MaxReadFileBytes = maxReadFileBytes;
        MaxWriteFileBytes = maxWriteFileBytes;
        MaxListEntries = maxListEntries;
        MaxSearchDepth = maxSearchDepth;
        MaxSearchResults = maxSearchResults;
        MaxSearchEntries = maxSearchEntries;
        MaxSearchFiles = maxSearchFiles;
        MaxSearchFileBytes = maxSearchFileBytes;
        MaxSearchTotalBytes = maxSearchTotalBytes;
        MaxToolOutputCharacters = maxToolOutputCharacters;
    }

    public IReadOnlyList<string> AllowedRootDirectories { get; }
    public int MaxReadFileBytes { get; }
    public int MaxWriteFileBytes { get; }
    public int MaxListEntries { get; }
    public int MaxSearchDepth { get; }
    public int MaxSearchResults { get; }
    public int MaxSearchEntries { get; }
    public int MaxSearchFiles { get; }
    public int MaxSearchFileBytes { get; }
    public long MaxSearchTotalBytes { get; }
    public int MaxToolOutputCharacters { get; }

    private static void ValidateRange(int value, int minimum, int maximum, string name)
    {
        if (value < minimum || value > maximum)
            throw new ArgumentOutOfRangeException(name, $"Value must be between {minimum} and {maximum}.");
    }
}

/// <summary>Factories for the nine confined filesystem tools and their safe default permissions.</summary>
public static class FileSystemTools
{
    private static readonly JsonSerializerOptions OutputJsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public static IReadOnlyList<IAgentTool> CreateTools(FileSystemToolOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var fileSystem = new SafeFileSystem(options);
        return Array.AsReadOnly<IAgentTool>(
        [
            new ListDirectoryTool(fileSystem),
            new ReadFileTool(fileSystem),
            new SearchFilesTool(fileSystem),
            new CreateFileTool(fileSystem),
            new EditFileTool(fileSystem),
            new CreateDirectoryTool(fileSystem),
            new DeleteFileTool(fileSystem),
            new DeleteDirectoryTool(fileSystem),
            new RenameFileTool(fileSystem)
        ]);
    }

    public static AgentToolRegistry CreateRegistry(FileSystemToolOptions options) =>
        new(CreateTools(options));

    /// <summary>
    /// All filesystem operations are allowed by default and still confined by SafeFileSystem
    /// to the configured allowed roots. The executor's external approval service is kept for
    /// tools whose permission is set to RequireApproval by another policy.
    /// </summary>
    public static AgentToolPermissionPolicy CreatePermissionPolicy() => new(
        new Dictionary<string, AgentToolPermission>(StringComparer.OrdinalIgnoreCase)
        {
            ["ListDirectory"] = AgentToolPermission.Allow,
            ["ReadFile"] = AgentToolPermission.Allow,
            ["SearchFiles"] = AgentToolPermission.Allow,
            ["CreateFile"] = AgentToolPermission.Allow,
            ["EditFile"] = AgentToolPermission.Allow,
            ["CreateDirectory"] = AgentToolPermission.Allow,
            ["DeleteFile"] = AgentToolPermission.Allow,
            ["DeleteDirectory"] = AgentToolPermission.Allow,
            ["RenameFile"] = AgentToolPermission.Allow
        });

    internal static IReadOnlyList<string> NormalizeAllowedRoots(IEnumerable<string> roots)
    {
        var normalized = new List<string>();
        var seen = new HashSet<string>(OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal);

        foreach (string root in roots)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(root);
            string fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            SafeFileSystem.EnsureNoReparsePoints(fullPath, allowMissingLeaf: false);
            FileAttributes attributes = File.GetAttributes(fullPath);
            if ((attributes & FileAttributes.Directory) == 0)
                throw new ArgumentException($"Allowed root is not a directory: '{fullPath}'.", nameof(roots));
            if (seen.Add(fullPath))
                normalized.Add(fullPath);
        }

        if (normalized.Count == 0)
            throw new ArgumentException("At least one existing allowed root directory is required.", nameof(roots));

        // Порядок сохраняется: первый корень (Workspace) остаётся основной рабочей
        // директорией для относительных путей даже при наличии более длинных доп. путей.
        return normalized.ToArray();
    }

    private sealed class ListDirectoryTool(SafeFileSystem fileSystem) : IAgentTool
    {
        private const string Schema = """
            {"type":"object","properties":{"path":{"type":"string","description":"Directory path, absolute within an allowed root or relative to the first allowed root. Omit to list that root."}},"additionalProperties":false}
            """;

        public AgentToolDefinition Definition { get; } = new(
            "ListDirectory",
            "Lists only the immediate children of a directory inside an allowed root. Reparse points are shown as links and never followed.",
            Schema);

        public Task<string> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            JsonElement root = ToolArguments.RequireObject(arguments);
            string? requestedPath = ToolArguments.OptionalString(root, "path");
            ResolvedPath directory = fileSystem.ResolveDirectory(requestedPath);

            var entries = new List<DirectoryEntry>();
            bool truncated = false;
            foreach (string entryPath in Directory.EnumerateFileSystemEntries(directory.FullPath))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (entries.Count >= fileSystem.Options.MaxListEntries)
                {
                    truncated = true;
                    break;
                }

                try
                {
                    FileAttributes attributes = File.GetAttributes(entryPath);
                    bool isReparsePoint = SafeFileSystem.IsReparsePoint(entryPath, attributes);
                    string type = isReparsePoint
                        ? "reparse-point"
                        : (attributes & FileAttributes.Directory) != 0 ? "directory" : "file";
                    entries.Add(new DirectoryEntry(Path.GetFileName(entryPath), type));
                }
                catch (FileNotFoundException)
                {
                    // The entry disappeared during enumeration; omit it.
                }
                catch (DirectoryNotFoundException)
                {
                    // The entry disappeared during enumeration; omit it.
                }
            }

            entries.Sort((left, right) => StringComparer.OrdinalIgnoreCase.Compare(left.Name, right.Name));
            string output = SerializeBounded(new
            {
                directory = directory.FullPath,
                entries,
                truncated
            }, fileSystem.Options.MaxToolOutputCharacters);
            return Task.FromResult(output);
        }
    }

    private sealed class ReadFileTool(SafeFileSystem fileSystem) : IAgentTool
    {
        private const string Schema = """
            {"type":"object","properties":{"path":{"type":"string"}},"required":["path"],"additionalProperties":false}
            """;

        public AgentToolDefinition Definition { get; } = new(
            "ReadFile",
            "Reads a bounded UTF-8 or BOM-marked UTF-16/UTF-32 text file inside an allowed root. Binary and oversized files are refused. Returns SHA-256 for safe EditFile concurrency checks.",
            Schema);

        public async Task<string> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            JsonElement root = ToolArguments.RequireObject(arguments);
            string path = ToolArguments.RequiredString(root, "path");
            ResolvedPath file = fileSystem.ResolveExistingFile(path);
            byte[] bytes = await fileSystem.ReadFileBytesAsync(
                file,
                fileSystem.Options.MaxReadFileBytes,
                cancellationToken).ConfigureAwait(false);
            string content = SafeFileSystem.DecodeText(bytes, file.FullPath);
            string hash = Convert.ToHexString(SHA256.HashData(bytes));

            return SerializeReadFileBounded(
                file.FullPath,
                hash,
                bytes.Length,
                content,
                fileSystem.Options.MaxToolOutputCharacters);
        }

        /// <summary>
        /// Полный файл, если ответ помещается в лимит; иначе — начало файла с truncated=true.
        /// Хеш всегда относится ко всему файлу, поэтому EditFile с old_text/new_text
        /// работает и для больших файлов.
        /// </summary>
        private static string SerializeReadFileBounded(
            string path,
            string sha256,
            int sizeBytes,
            string content,
            int maximumCharacters)
        {
            string Serialize(int length, bool truncated) => JsonSerializer.Serialize(new
            {
                path,
                sha256,
                sizeBytes,
                truncated,
                content = truncated ? content[..length] : content
            }, OutputJsonOptions);

            string full = Serialize(content.Length, truncated: false);
            if (full.Length <= maximumCharacters)
                return full;

            int low = 0;
            int high = content.Length;
            string? best = null;
            while (low <= high)
            {
                int middle = low + (high - low) / 2;
                // Не разрываем суррогатную пару при обрезке строки.
                if (middle > 0 && char.IsHighSurrogate(content[middle - 1]))
                    middle--;
                if (middle < 0)
                    middle = 0;

                string candidate = Serialize(middle, truncated: true);
                if (candidate.Length <= maximumCharacters)
                {
                    best = candidate;
                    low = middle + 1;
                }
                else if (middle == 0)
                {
                    break;
                }
                else
                {
                    high = middle - 1;
                }
            }

            return best ?? throw new InvalidDataException("Tool output exceeds the configured result-size limit.");
        }
    }

    private sealed class SearchFilesTool(SafeFileSystem fileSystem) : IAgentTool
    {
        private const string Schema = """
            {"type":"object","properties":{"path":{"type":"string","description":"Starting directory; absolute within an allowed root or relative to the first allowed root. Omit to search that root."},"name_contains":{"type":"string","description":"Optional case-insensitive substring in the file name."},"content_contains":{"type":"string","description":"Optional case-insensitive substring in text file contents."}},"additionalProperties":false}
            """;

        public AgentToolDefinition Definition { get; } = new(
            "SearchFiles",
            "Searches within a bounded directory tree. If both name_contains and content_contains are set, both must match. Binary, oversized, and reparse-point entries are skipped; depth, entry, file, byte, and result counts are limited.",
            Schema);

        public async Task<string> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            JsonElement root = ToolArguments.RequireObject(arguments);
            string? requestedPath = ToolArguments.OptionalString(root, "path");
            string? nameQuery = ToolArguments.OptionalString(root, "name_contains");
            string? contentQuery = ToolArguments.OptionalString(root, "content_contains");
            if (string.IsNullOrWhiteSpace(nameQuery) && string.IsNullOrWhiteSpace(contentQuery))
                throw new ArgumentException("Provide name_contains, content_contains, or both.", nameof(arguments));
            if (nameQuery is { Length: > 256 } || contentQuery is { Length: > 2_048 })
                throw new ArgumentException("Search query is too long.", nameof(arguments));

            ResolvedPath start = fileSystem.ResolveDirectory(requestedPath);
            var results = new List<SearchResult>();
            var pending = new Stack<(string Path, int Depth)>();
            pending.Push((start.FullPath, 0));
            int entriesVisited = 0;
            int filesScanned = 0;
            int skippedFiles = 0;
            long bytesScanned = 0;
            bool truncated = false;

            while (pending.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (entriesVisited >= fileSystem.Options.MaxSearchEntries ||
                    filesScanned >= fileSystem.Options.MaxSearchFiles ||
                    results.Count >= fileSystem.Options.MaxSearchResults)
                {
                    truncated = true;
                    break;
                }

                (string directoryPath, int depth) = pending.Pop();
                fileSystem.ResolveExistingDirectory(directoryPath);

                foreach (string childPath in Directory.EnumerateFileSystemEntries(directoryPath))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (entriesVisited >= fileSystem.Options.MaxSearchEntries ||
                        filesScanned >= fileSystem.Options.MaxSearchFiles ||
                        results.Count >= fileSystem.Options.MaxSearchResults)
                    {
                        truncated = true;
                        break;
                    }
                    entriesVisited++;

                    FileAttributes attributes;
                    try
                    {
                        attributes = File.GetAttributes(childPath);
                        if (SafeFileSystem.IsReparsePoint(childPath, attributes))
                        {
                            skippedFiles++;
                            continue;
                        }
                    }
                    catch (FileNotFoundException)
                    {
                        skippedFiles++;
                        continue;
                    }
                    catch (DirectoryNotFoundException)
                    {
                        skippedFiles++;
                        continue;
                    }

                    if ((attributes & FileAttributes.Directory) != 0)
                    {
                        if (depth < fileSystem.Options.MaxSearchDepth)
                            pending.Push((childPath, depth + 1));
                        continue;
                    }

                    filesScanned++;
                    string fileName = Path.GetFileName(childPath);
                    bool matchesName = nameQuery is null ||
                        fileName.Contains(nameQuery, StringComparison.OrdinalIgnoreCase);
                    if (!matchesName)
                        continue;

                    bool matchesContent = true;
                    if (contentQuery is not null)
                    {
                        try
                        {
                            FileInfo info = new(childPath);
                            if (info.Length > fileSystem.Options.MaxSearchFileBytes ||
                                bytesScanned + info.Length > fileSystem.Options.MaxSearchTotalBytes)
                            {
                                skippedFiles++;
                                if (bytesScanned + info.Length > fileSystem.Options.MaxSearchTotalBytes)
                                {
                                    truncated = true;
                                    pending.Clear();
                                    break;
                                }
                                continue;
                            }

                            byte[] bytes = await fileSystem.ReadFileBytesAsync(
                                new ResolvedPath(childPath, start.Root),
                                fileSystem.Options.MaxSearchFileBytes,
                                cancellationToken).ConfigureAwait(false);
                            if (bytesScanned + bytes.Length > fileSystem.Options.MaxSearchTotalBytes)
                            {
                                truncated = true;
                                pending.Clear();
                                break;
                            }
                            bytesScanned += bytes.Length;
                            string text = SafeFileSystem.DecodeText(bytes, childPath);
                            matchesContent = text.Contains(contentQuery, StringComparison.OrdinalIgnoreCase);
                        }
                        catch (InvalidDataException)
                        {
                            skippedFiles++;
                            continue;
                        }
                        catch (IOException)
                        {
                            skippedFiles++;
                            continue;
                        }
                        catch (UnauthorizedAccessException)
                        {
                            skippedFiles++;
                            continue;
                        }
                    }

                    if (matchesName && matchesContent)
                    {
                        results.Add(new SearchResult(
                            childPath,
                            fileName,
                            nameQuery is not null && contentQuery is not null ? "name-and-content" :
                            nameQuery is not null ? "name" : "content"));
                    }
                }
            }

            string output = SerializeBounded(new
            {
                root = start.FullPath,
                results,
                entriesVisited,
                filesScanned,
                bytesScanned,
                skippedFiles,
                truncated
            }, fileSystem.Options.MaxToolOutputCharacters);
            return output;
        }
    }

    private sealed class CreateFileTool(SafeFileSystem fileSystem) : IAgentTool
    {
        private const string Schema = """
            {"type":"object","properties":{"path":{"type":"string"},"content":{"type":"string"}},"required":["path","content"],"additionalProperties":false}
            """;

        public AgentToolDefinition Definition { get; } = new(
            "CreateFile",
            "Creates a new UTF-8 text file inside an allowed root. It never overwrites an existing file.",
            Schema);

        public async Task<string> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            JsonElement root = ToolArguments.RequireObject(arguments);
            string path = ToolArguments.RequiredString(root, "path");
            string content = ToolArguments.RequiredString(root, "content", allowEmpty: true);
            byte[] bytes = SafeFileSystem.EncodeText(content, fileSystem.Options.MaxWriteFileBytes);
            ResolvedPath target = fileSystem.ResolvePath(path, allowMissingLeaf: true);
            string parent = Path.GetDirectoryName(target.FullPath)
                ?? throw new UnauthorizedAccessException("Target must be a file inside an allowed directory.");
            fileSystem.ResolveExistingDirectory(parent);

            string temporaryPath = SafeFileSystem.CreateTemporaryPath(target.FullPath);
            try
            {
                await fileSystem.WriteTemporaryFileAsync(temporaryPath, bytes, cancellationToken).ConfigureAwait(false);
                fileSystem.EnsurePathIsSafe(target.FullPath, allowMissingLeaf: true);
                File.Move(temporaryPath, target.FullPath);
                fileSystem.EnsurePathIsSafe(target.FullPath, allowMissingLeaf: false);

                return SerializeBounded(new
                {
                    path = target.FullPath,
                    created = true,
                    bytes = bytes.Length
                }, fileSystem.Options.MaxToolOutputCharacters);
            }
            finally
            {
                SafeFileSystem.TryDeleteTemporaryFile(temporaryPath);
            }
        }
    }

    private sealed class EditFileTool(SafeFileSystem fileSystem) : IAgentTool
    {
        private const string Schema = """
            {"type":"object","properties":{"path":{"type":"string"},"expected_sha256":{"type":"string","description":"SHA-256 returned by ReadFile; prevents overwriting a file changed since it was read."},"old_text":{"type":"string","description":"Exact existing text to replace, including whitespace. Must occur exactly once in the file. Use with new_text instead of content."},"new_text":{"type":"string","description":"Replacement text for old_text. May be empty to delete old_text."},"content":{"type":"string","description":"Complete replacement content, not a patch. Do not combine with old_text/new_text."}},"required":["path","expected_sha256"],"additionalProperties":false}
            """;

        public AgentToolDefinition Definition { get; } = new(
            "EditFile",
            "Edits an existing text file inside an allowed root. Requires the current SHA-256 from ReadFile (it covers the whole file). Preferred: provide old_text and new_text to replace one exact fragment (old_text must match exactly once). Alternative: provide content to replace the complete file. Writes a same-directory temporary file and atomically replaces the target while retaining a backup.",
            Schema);

        public async Task<string> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            JsonElement root = ToolArguments.RequireObject(arguments);
            string path = ToolArguments.RequiredString(root, "path");
            string expectedHash = ToolArguments.RequiredString(root, "expected_sha256");
            string? content = ToolArguments.OptionalString(root, "content");
            string? oldText = ToolArguments.OptionalString(root, "old_text");
            string? newText = ToolArguments.OptionalString(root, "new_text");
            if (expectedHash.Length != 64 || !expectedHash.All(Uri.IsHexDigit))
                throw new ArgumentException("expected_sha256 must contain exactly 64 hexadecimal characters.", nameof(arguments));

            bool hasPartial = oldText is not null || newText is not null;
            if (content is not null && hasPartial)
                throw new ArgumentException("Provide either content, or old_text with new_text, not both.", nameof(arguments));
            if (content is null && (oldText is null || newText is null))
                throw new ArgumentException("Provide content, or both old_text and new_text.", nameof(arguments));
            if (oldText is not null && oldText.Length == 0)
                throw new ArgumentException("old_text cannot be empty.", nameof(arguments));

            ResolvedPath target = fileSystem.ResolveExistingFile(path);
            byte[] originalBytes = await fileSystem.ReadFileBytesAsync(
                target,
                fileSystem.Options.MaxWriteFileBytes,
                cancellationToken).ConfigureAwait(false);
            string originalText = SafeFileSystem.DecodeText(originalBytes, target.FullPath);
            EnsureExpectedHash(originalBytes, expectedHash);

            string updatedText;
            if (content is not null)
            {
                updatedText = content;
            }
            else
            {
                int matchIndex = originalText.IndexOf(oldText!, StringComparison.Ordinal);
                if (matchIndex < 0)
                    throw new ArgumentException("old_text was not found in the file. ReadFile again and copy the exact text, including whitespace and line breaks.", nameof(arguments));
                int secondMatch = originalText.IndexOf(oldText!, matchIndex + oldText!.Length, StringComparison.Ordinal);
                if (secondMatch >= 0)
                    throw new ArgumentException("old_text matches more than once. Include more surrounding text so that it matches exactly once.", nameof(arguments));
                updatedText = originalText[..matchIndex] + newText! + originalText[(matchIndex + oldText.Length)..];
            }

            byte[] newBytes = SafeFileSystem.EncodeText(updatedText, fileSystem.Options.MaxWriteFileBytes);

            string parent = Path.GetDirectoryName(target.FullPath)
                ?? throw new UnauthorizedAccessException("Target must be a file inside an allowed directory.");
            fileSystem.ResolveExistingDirectory(parent);
            string temporaryPath = SafeFileSystem.CreateTemporaryPath(target.FullPath);
            string backupPath = SafeFileSystem.CreateBackupPath(target.FullPath);

            try
            {
                await fileSystem.WriteTemporaryFileAsync(temporaryPath, newBytes, cancellationToken).ConfigureAwait(false);
                fileSystem.EnsurePathIsSafe(target.FullPath, allowMissingLeaf: false);
                fileSystem.EnsurePathIsSafe(backupPath, allowMissingLeaf: true);

                byte[] currentBytes = await fileSystem.ReadFileBytesAsync(
                    target,
                    fileSystem.Options.MaxWriteFileBytes,
                    cancellationToken).ConfigureAwait(false);
                EnsureExpectedHash(currentBytes, expectedHash);
                fileSystem.EnsurePathIsSafe(target.FullPath, allowMissingLeaf: false);

                File.Replace(temporaryPath, target.FullPath, backupPath, ignoreMetadataErrors: true);
                fileSystem.EnsurePathIsSafe(target.FullPath, allowMissingLeaf: false);
                fileSystem.EnsurePathIsSafe(backupPath, allowMissingLeaf: false);

                return SerializeBounded(new
                {
                    path = target.FullPath,
                    updated = true,
                    sha256 = Convert.ToHexString(SHA256.HashData(newBytes)),
                    backupPath
                }, fileSystem.Options.MaxToolOutputCharacters);
            }
            finally
            {
                SafeFileSystem.TryDeleteTemporaryFile(temporaryPath);
            }
        }

        private static void EnsureExpectedHash(byte[] bytes, string expectedHash)
        {
            string actualHash = Convert.ToHexString(SHA256.HashData(bytes));
            if (!string.Equals(actualHash, expectedHash, StringComparison.OrdinalIgnoreCase))
                throw new IOException("File changed since it was read; EditFile refused to overwrite it.");
        }
    }

    private sealed class CreateDirectoryTool(SafeFileSystem fileSystem) : IAgentTool
    {
        private const string Schema = """
            {"type":"object","properties":{"path":{"type":"string","description":"Directory to create; absolute within an allowed root or relative to the first allowed root. Missing parent directories are created too."}},"required":["path"],"additionalProperties":false}
            """;

        public AgentToolDefinition Definition { get; } = new(
            "CreateDirectory",
            "Creates a directory, including any missing parent directories, inside an allowed root. Succeeds without changes if the directory already exists; fails if a file occupies the path.",
            Schema);

        public Task<string> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            JsonElement root = ToolArguments.RequireObject(arguments);
            string path = ToolArguments.RequiredString(root, "path");
            DirectoryCreationPlan plan = fileSystem.PlanDirectoryCreation(path);

            int createdCount = 0;
            foreach (string directory in plan.MissingDirectories)
            {
                cancellationToken.ThrowIfCancellationRequested();

                // Each level is created only after its parent was verified, one level at a time.
                fileSystem.EnsurePathIsSafe(directory, allowMissingLeaf: true);
                Directory.CreateDirectory(directory);
                fileSystem.EnsurePathIsSafe(directory, allowMissingLeaf: false);
                createdCount++;
            }

            return Task.FromResult(SerializeBounded(new
            {
                path = plan.FullPath,
                created = createdCount > 0,
                createdDirectories = createdCount
            }, fileSystem.Options.MaxToolOutputCharacters));
        }
    }

    private sealed class DeleteFileTool(SafeFileSystem fileSystem) : IAgentTool
    {
        private const string Schema = """
            {"type":"object","properties":{"path":{"type":"string"}},"required":["path"],"additionalProperties":false}
            """;

        public AgentToolDefinition Definition { get; } = new(
            "DeleteFile",
            "Permanently deletes one existing file inside an allowed root. The file is not moved to a recycle bin. Directories and reparse points are refused.",
            Schema);

        public Task<string> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            JsonElement root = ToolArguments.RequireObject(arguments);
            string path = ToolArguments.RequiredString(root, "path");
            ResolvedPath target = fileSystem.ResolveExistingFile(path);

            fileSystem.EnsurePathIsSafe(target.FullPath, allowMissingLeaf: false);
            File.Delete(target.FullPath);

            return Task.FromResult(SerializeBounded(new
            {
                path = target.FullPath,
                deleted = true
            }, fileSystem.Options.MaxToolOutputCharacters));
        }
    }

    private sealed class DeleteDirectoryTool(SafeFileSystem fileSystem) : IAgentTool
    {
        /// <summary>Maximum number of entries (files and directories) one recursive delete may remove.</summary>
        private const int MaxDeleteEntries = 10_000;

        private const string Schema = """
            {"type":"object","properties":{"path":{"type":"string"},"recursive":{"type":"boolean","description":"When true, deletes the directory together with all of its contents. Default is false: only an empty directory is deleted."}},"required":["path"],"additionalProperties":false}
            """;

        public AgentToolDefinition Definition { get; } = new(
            "DeleteDirectory",
            "Permanently deletes a directory inside an allowed root. By default only an empty directory is deleted; set recursive to true to delete its contents too. Nothing is moved to a recycle bin. Allowed roots themselves, directories containing an allowed root, trees with reparse points, and trees with more than 10000 entries are refused.",
            Schema);

        public Task<string> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            JsonElement root = ToolArguments.RequireObject(arguments);
            string path = ToolArguments.RequiredString(root, "path");
            bool recursive = ToolArguments.OptionalBoolean(root, "recursive") ?? false;
            ResolvedPath target = fileSystem.ResolveExistingDirectory(path);

            if (fileSystem.IsOrContainsAllowedRoot(target.FullPath))
                throw new ArgumentException("An allowed root directory, or a directory that contains one, cannot be deleted.");

            int deletedFiles = 0;
            int deletedDirectories = 0;

            if (!recursive)
            {
                if (Directory.EnumerateFileSystemEntries(target.FullPath).Any())
                    throw new ArgumentException("Directory is not empty. Set recursive to true to delete it together with its contents.");

                fileSystem.EnsurePathIsSafe(target.FullPath, allowMissingLeaf: false);
                Directory.Delete(target.FullPath, recursive: false);
                deletedDirectories = 1;
            }
            else
            {
                DeletionPlan plan = BuildPlan(target.FullPath, cancellationToken);

                // Files first, then directories from the deepest level up. Directory.Delete is never
                // recursive here, so content that appeared after the scan makes it fail instead of being removed.
                foreach (string file in plan.Files)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    fileSystem.EnsurePathIsSafe(file, allowMissingLeaf: true);
                    File.Delete(file);
                    deletedFiles++;
                }

                for (int i = plan.Directories.Count - 1; i >= 0; i--)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string directory = plan.Directories[i];
                    fileSystem.EnsurePathIsSafe(directory, allowMissingLeaf: false);
                    Directory.Delete(directory, recursive: false);
                    deletedDirectories++;
                }
            }

            return Task.FromResult(SerializeBounded(new
            {
                path = target.FullPath,
                deleted = true,
                deletedFiles,
                deletedDirectories
            }, fileSystem.Options.MaxToolOutputCharacters));
        }

        /// <summary>Scans the tree without following links; refuses reparse points and oversized trees before anything is deleted.</summary>
        private DeletionPlan BuildPlan(string rootDirectory, CancellationToken cancellationToken)
        {
            var directories = new List<string>();
            var files = new List<string>();
            var pending = new Stack<string>();
            int entryCount = 0;
            pending.Push(rootDirectory);

            while (pending.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string current = pending.Pop();
                directories.Add(current); // A parent is always added before its children.

                foreach (string entry in Directory.EnumerateFileSystemEntries(current))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (++entryCount > MaxDeleteEntries)
                        throw new ArgumentException($"Directory contains more than {MaxDeleteEntries} entries; refusing to delete it in one call.");

                    FileAttributes attributes = File.GetAttributes(entry);
                    if (SafeFileSystem.IsReparsePoint(entry, attributes))
                        throw new ArgumentException($"Directory contains a symbolic link, junction, or other reparse point ('{Path.GetFileName(entry)}'); refusing to delete it.");

                    if ((attributes & FileAttributes.Directory) != 0)
                        pending.Push(entry);
                    else
                        files.Add(entry);
                }
            }

            return new DeletionPlan(directories, files);
        }

        private sealed record DeletionPlan(IReadOnlyList<string> Directories, IReadOnlyList<string> Files);
    }

    private sealed class RenameFileTool(SafeFileSystem fileSystem) : IAgentTool
    {
        private const string Schema = """
            {"type":"object","properties":{"path":{"type":"string"},"new_name":{"type":"string","description":"New file name only, without a directory part. The file stays in its current directory."}},"required":["path","new_name"],"additionalProperties":false}
            """;

        public AgentToolDefinition Definition { get; } = new(
            "RenameFile",
            "Renames an existing file inside an allowed root. The file stays in its directory; new_name must be a plain file name. It never overwrites an existing file or directory.",
            Schema);

        public Task<string> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            JsonElement root = ToolArguments.RequireObject(arguments);
            string path = ToolArguments.RequiredString(root, "path");
            string newName = ToolArguments.RequiredString(root, "new_name");

            ResolvedPath source = fileSystem.ResolveExistingFile(path);
            string parent = Path.GetDirectoryName(source.FullPath)
                ?? throw new UnauthorizedAccessException("Target must be a file inside an allowed directory.");
            ResolvedPath destination = fileSystem.ResolvePath(
                BuildDestinationPath(parent, newName),
                allowMissingLeaf: true);

            if (string.Equals(source.FullPath, destination.FullPath, StringComparison.Ordinal))
                throw new ArgumentException("new_name is the same as the current file name.");

            // A change of letter case only (Windows) points at the file being renamed, so it is not a collision.
            bool caseOnlyChange = SafeFileSystem.PathsEqual(source.FullPath, destination.FullPath);
            if (!caseOnlyChange && (File.Exists(destination.FullPath) || Directory.Exists(destination.FullPath)))
                throw new ArgumentException($"A file or directory named '{newName}' already exists in that directory.");

            fileSystem.EnsurePathIsSafe(source.FullPath, allowMissingLeaf: false);
            fileSystem.EnsurePathIsSafe(destination.FullPath, allowMissingLeaf: true);
            File.Move(source.FullPath, destination.FullPath);
            fileSystem.EnsurePathIsSafe(destination.FullPath, allowMissingLeaf: false);

            return Task.FromResult(SerializeBounded(new
            {
                path = destination.FullPath,
                previousPath = source.FullPath,
                renamed = true
            }, fileSystem.Options.MaxToolOutputCharacters));
        }

        private static string BuildDestinationPath(string parent, string newName)
        {
            if (newName is "." or ".." || newName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                throw new ArgumentException("new_name must be a plain file name without directory parts or invalid characters.");

            // GetFullPath may silently normalize a name (for example trailing dots on Windows); refuse such names.
            string destination = Path.GetFullPath(Path.Combine(parent, newName));
            string? destinationParent = Path.GetDirectoryName(destination);
            if (!string.Equals(Path.GetFileName(destination), newName, StringComparison.Ordinal) ||
                destinationParent is null ||
                !SafeFileSystem.PathsEqual(destinationParent, parent))
            {
                throw new ArgumentException("new_name is not a valid file name on this system.");
            }

            return destination;
        }
    }

    private static string SerializeBounded<T>(T value, int maximumCharacters)
    {
        string output = JsonSerializer.Serialize(value, OutputJsonOptions);
        if (output.Length > maximumCharacters)
            throw new InvalidDataException("Tool output exceeds the configured result-size limit.");
        return output;
    }

    private sealed record DirectoryEntry(string Name, string Type);
    private sealed record SearchResult(string Path, string Name, string MatchedBy);

    internal sealed class SafeFileSystem
    {
        private readonly string _primaryRoot;
        private readonly IReadOnlyList<string> _roots;

        public SafeFileSystem(FileSystemToolOptions options)
        {
            Options = options;
            _roots = options.AllowedRootDirectories;
            _primaryRoot = _roots[0];
        }

        public FileSystemToolOptions Options { get; }

        public ResolvedPath ResolveDirectory(string? requestedPath)
        {
            ResolvedPath resolved = ResolvePath(requestedPath, allowMissingLeaf: false, allowEmptyPath: true);
            EnsurePathIsSafe(resolved.FullPath, allowMissingLeaf: false);
            FileAttributes attributes = File.GetAttributes(resolved.FullPath);
            if ((attributes & FileAttributes.Directory) == 0)
                throw new ArgumentException("The requested path is not a directory.", nameof(requestedPath));
            return resolved;
        }

        public ResolvedPath ResolveExistingDirectory(string path)
        {
            ResolvedPath resolved = ResolvePath(path, allowMissingLeaf: false, allowEmptyPath: false);
            FileAttributes attributes = File.GetAttributes(resolved.FullPath);
            if ((attributes & FileAttributes.Directory) == 0)
                throw new IOException("Expected a directory.");
            return resolved;
        }

        public ResolvedPath ResolveExistingFile(string path)
        {
            ResolvedPath resolved = ResolvePath(path, allowMissingLeaf: false, allowEmptyPath: false);
            FileAttributes attributes = File.GetAttributes(resolved.FullPath);
            if ((attributes & FileAttributes.Directory) != 0)
                throw new ArgumentException("The requested path is a directory, not a file.", nameof(path));
            return resolved;
        }

        public ResolvedPath ResolvePath(
            string? requestedPath,
            bool allowMissingLeaf,
            bool allowEmptyPath = false)
        {
            string fullPath;
            if (string.IsNullOrWhiteSpace(requestedPath))
            {
                if (!allowEmptyPath)
                    throw new ArgumentException("A non-empty path is required.", nameof(requestedPath));
                fullPath = _primaryRoot;
            }
            else
            {
                string input = requestedPath.Trim();
                fullPath = Path.GetFullPath(Path.IsPathRooted(input)
                    ? input
                    : Path.Combine(_primaryRoot, input));
            }

            string? matchedRoot = FindContainingRoot(fullPath);
            if (matchedRoot is null)
                throw new UnauthorizedAccessException("Path is outside the configured allowed roots.");

            EnsurePathIsSafe(fullPath, allowMissingLeaf);
            return new ResolvedPath(fullPath, matchedRoot);
        }

        public void EnsurePathIsSafe(string path, bool allowMissingLeaf)
        {
            string fullPath = Path.GetFullPath(path);
            if (FindContainingRoot(fullPath) is null)
                throw new UnauthorizedAccessException("Path is outside the configured allowed roots.");
            EnsureNoReparsePoints(fullPath, allowMissingLeaf);
        }

        public async Task<byte[]> ReadFileBytesAsync(
            ResolvedPath file,
            int maximumBytes,
            CancellationToken cancellationToken)
        {
            EnsurePathIsSafe(file.FullPath, allowMissingLeaf: false);
            FileAttributes attributes = File.GetAttributes(file.FullPath);
            if ((attributes & FileAttributes.Directory) != 0)
                throw new IOException("Cannot read a directory as a file.");

            await using var stream = new FileStream(
                file.FullPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 8192,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (stream.Length > maximumBytes)
                throw new InvalidDataException($"File exceeds the configured {maximumBytes}-byte limit.");

            using var output = new MemoryStream((int)Math.Min(stream.Length, maximumBytes));
            byte[] buffer = new byte[8192];
            int total = 0;
            while (true)
            {
                int read = await stream.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                    break;
                total += read;
                if (total > maximumBytes)
                    throw new InvalidDataException($"File exceeds the configured {maximumBytes}-byte limit.");
                output.Write(buffer, 0, read);
            }

            EnsurePathIsSafe(file.FullPath, allowMissingLeaf: false);
            return output.ToArray();
        }

        public async Task WriteTemporaryFileAsync(
            string path,
            byte[] bytes,
            CancellationToken cancellationToken)
        {
            EnsurePathIsSafe(path, allowMissingLeaf: true);
            await using var stream = new FileStream(
                path,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 8192,
                FileOptions.Asynchronous | FileOptions.WriteThrough);
            await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            stream.Flush(flushToDisk: true);
        }

        /// <summary>
        /// Resolves a directory path whose trailing components may not exist yet. Finds the deepest existing
        /// ancestor, verifies it, and lists the missing directories (shallowest first) without creating anything.
        /// </summary>
        public DirectoryCreationPlan PlanDirectoryCreation(string requestedPath)
        {
            if (string.IsNullOrWhiteSpace(requestedPath))
                throw new ArgumentException("A non-empty path is required.", nameof(requestedPath));

            string input = requestedPath.Trim();
            string fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.IsPathRooted(input)
                ? input
                : Path.Combine(_primaryRoot, input)));
            if (FindContainingRoot(fullPath) is null)
                throw new UnauthorizedAccessException("Path is outside the configured allowed roots.");

            var missing = new Stack<string>();
            string existing = fullPath;
            while (!Directory.Exists(existing))
            {
                if (File.Exists(existing))
                    throw new ArgumentException($"A file already exists at '{existing}'.");

                missing.Push(existing);
                string? parent = Path.GetDirectoryName(existing);
                if (parent is null || FindContainingRoot(parent) is null)
                    throw new UnauthorizedAccessException("Path is outside the configured allowed roots.");
                existing = parent;
            }

            EnsurePathIsSafe(existing, allowMissingLeaf: false);
            return new DirectoryCreationPlan(fullPath, missing.ToArray());
        }

        /// <summary>True when the directory is an allowed root or contains one, so deleting it would remove a root.</summary>
        public bool IsOrContainsAllowedRoot(string fullPath)
        {
            foreach (string root in _roots)
            {
                if (IsSameOrDescendant(fullPath, root))
                    return true;
            }

            return false;
        }

        internal static bool PathsEqual(string left, string right) =>
            string.Equals(left, right, PathComparison);

        private static bool IsSameOrDescendant(string ancestor, string path)
        {
            string relative = Path.GetRelativePath(ancestor, path);
            return relative == "." ||
                (!Path.IsPathRooted(relative) &&
                 relative != ".." &&
                 !relative.StartsWith(".." + Path.DirectorySeparatorChar, PathComparison) &&
                 !relative.StartsWith(".." + Path.AltDirectorySeparatorChar, PathComparison));
        }

        private string? FindContainingRoot(string fullPath)
        {
            foreach (string root in _roots)
            {
                try
                {
                    string relative = Path.GetRelativePath(root, fullPath);
                    if (relative == "." ||
                        (!Path.IsPathRooted(relative) &&
                         relative != ".." &&
                         !relative.StartsWith(".." + Path.DirectorySeparatorChar, PathComparison) &&
                         !relative.StartsWith(".." + Path.AltDirectorySeparatorChar, PathComparison)))
                    {
                        return root;
                    }
                }
                catch (ArgumentException)
                {
                    // Different volumes or roots are not contained.
                }
            }

            return null;
        }

        private static StringComparison PathComparison =>
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        internal static void EnsureNoReparsePoints(string fullPath, bool allowMissingLeaf)
        {
            string? volumeRoot = Path.GetPathRoot(fullPath);
            if (string.IsNullOrEmpty(volumeRoot))
                throw new UnauthorizedAccessException("Path has no filesystem root.");

            CheckComponent(volumeRoot, isLeaf: false, allowMissingLeaf: false);
            string relative = Path.GetRelativePath(volumeRoot, fullPath);
            string[] components = relative.Split(
                [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                StringSplitOptions.RemoveEmptyEntries);
            string current = volumeRoot;

            for (int i = 0; i < components.Length; i++)
            {
                current = Path.Combine(current, components[i]);
                bool isLeaf = i == components.Length - 1;
                CheckComponent(current, isLeaf, allowMissingLeaf);
                if (!isLeaf && (File.GetAttributes(current) & FileAttributes.Directory) == 0)
                    throw new IOException("A path component is not a directory.");
            }
        }

        private static void CheckComponent(string path, bool isLeaf, bool allowMissingLeaf)
        {
            FileAttributes attributes;
            try
            {
                attributes = File.GetAttributes(path);
            }
            catch (Exception exception) when (
                isLeaf && allowMissingLeaf &&
                exception is FileNotFoundException or DirectoryNotFoundException)
            {
                return;
            }

            if (IsReparsePoint(path, attributes))
                throw new UnauthorizedAccessException("Paths containing symbolic links, junctions, or other reparse points are not allowed.");
        }

        internal static bool IsReparsePoint(string path, FileAttributes attributes)
        {
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                return true;

            FileSystemInfo info = (attributes & FileAttributes.Directory) != 0
                ? new DirectoryInfo(path)
                : new FileInfo(path);
            return info.LinkTarget is not null;
        }

        internal static string DecodeText(byte[] bytes, string path)
        {
            if (IsKnownBinary(bytes))
                throw new InvalidDataException($"'{path}' appears to be a binary file; it was not read as text.");

            try
            {
                Encoding encoding;
                int offset;
                if (StartsWith(bytes, 0x00, 0x00, 0xFE, 0xFF))
                {
                    encoding = new UTF32Encoding(bigEndian: true, byteOrderMark: true, throwOnInvalidCharacters: true);
                    offset = 4;
                }
                else if (StartsWith(bytes, 0xFF, 0xFE, 0x00, 0x00))
                {
                    encoding = new UTF32Encoding(bigEndian: false, byteOrderMark: true, throwOnInvalidCharacters: true);
                    offset = 4;
                }
                else if (StartsWith(bytes, 0xEF, 0xBB, 0xBF))
                {
                    encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true, throwOnInvalidBytes: true);
                    offset = 3;
                }
                else if (StartsWith(bytes, 0xFE, 0xFF))
                {
                    encoding = new UnicodeEncoding(bigEndian: true, byteOrderMark: true, throwOnInvalidBytes: true);
                    offset = 2;
                }
                else if (StartsWith(bytes, 0xFF, 0xFE))
                {
                    encoding = new UnicodeEncoding(bigEndian: false, byteOrderMark: true, throwOnInvalidBytes: true);
                    offset = 2;
                }
                else
                {
                    encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
                    offset = 0;
                    if (LooksBinary(bytes))
                        throw new InvalidDataException($"'{path}' appears to be a binary file; it was not read as text.");
                }

                string text = encoding.GetString(bytes, offset, bytes.Length - offset);
                if (LooksBinaryText(text))
                    throw new InvalidDataException($"'{path}' appears to be a binary file; it was not read as text.");
                return text;
            }
            catch (DecoderFallbackException exception)
            {
                throw new InvalidDataException($"'{path}' is not valid supported text and was not read.", exception);
            }
        }

        internal static byte[] EncodeText(string content, int maximumBytes)
        {
            if (content.IndexOf('\0') >= 0)
                throw new ArgumentException("NUL characters are not accepted as text-file content.", nameof(content));

            var encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
            int byteCount = encoding.GetByteCount(content);
            if (byteCount > maximumBytes)
                throw new ArgumentException($"Content exceeds the configured {maximumBytes}-byte write limit.", nameof(content));
            return encoding.GetBytes(content);
        }

        internal static string CreateTemporaryPath(string targetPath)
        {
            string parent = Path.GetDirectoryName(targetPath)
                ?? throw new UnauthorizedAccessException("Target has no parent directory.");
            string name = Path.GetFileName(targetPath);
            return Path.Combine(parent, $".{name}.lap-agent-{Guid.NewGuid():N}.tmp");
        }

        internal static string CreateBackupPath(string targetPath) =>
            targetPath + $".lap-agent-backup-{Guid.NewGuid():N}.bak";

        internal static void TryDeleteTemporaryFile(string path)
        {
            try
            {
                File.Delete(path);
            }
            catch (IOException)
            {
                // A failed cleanup does not replace the primary operation error.
            }
            catch (UnauthorizedAccessException)
            {
                // A failed cleanup does not replace the primary operation error.
            }
        }

        private static bool StartsWith(byte[] bytes, params byte[] prefix)
        {
            if (bytes.Length < prefix.Length)
                return false;
            for (int i = 0; i < prefix.Length; i++)
            {
                if (bytes[i] != prefix[i])
                    return false;
            }
            return true;
        }

        private static bool LooksBinary(byte[] bytes)
        {
            if (bytes.Length == 0)
                return false;
            if (bytes.Contains((byte)0))
                return true;
            int sampleLength = Math.Min(bytes.Length, 8_192);
            int controls = 0;
            for (int i = 0; i < sampleLength; i++)
            {
                byte value = bytes[i];
                if (value == 0 || value == 0x7F || value < 0x20 && value is not (0x09 or 0x0A or 0x0D))
                    controls++;
            }
            return controls >= Math.Max(1, sampleLength / 100);
        }

        private static bool LooksBinaryText(string text)
        {
            if (text.Length == 0)
                return false;
            if (text.Contains('\0'))
                return true;
            int sampleLength = Math.Min(text.Length, 8_192);
            int controls = 0;
            for (int i = 0; i < sampleLength; i++)
            {
                char value = text[i];
                if (value == '\0' || value == '\u007F' || value < ' ' && value is not ('\t' or '\n' or '\r'))
                    controls++;
            }
            return controls >= Math.Max(1, sampleLength / 100);
        }

        private static bool IsKnownBinary(byte[] bytes) =>
            StartsWith(bytes, 0x4D, 0x5A) || // PE/Windows executable
            StartsWith(bytes, 0x7F, 0x45, 0x4C, 0x46) || // ELF
            StartsWith(bytes, 0x89, 0x50, 0x4E, 0x47) || // PNG
            StartsWith(bytes, 0xFF, 0xD8, 0xFF) || // JPEG
            StartsWith(bytes, 0x47, 0x49, 0x46, 0x38) || // GIF
            StartsWith(bytes, 0x50, 0x4B, 0x03, 0x04) || // ZIP-based formats
            StartsWith(bytes, 0x25, 0x50, 0x44, 0x46, 0x2D) || // PDF
            StartsWith(bytes, 0x53, 0x51, 0x4C, 0x69, 0x74, 0x65) || // SQLite
            StartsWith(bytes, 0x1F, 0x8B) || // gzip
            StartsWith(bytes, 0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C); // 7-Zip
    }

    private sealed class ToolArguments
    {
        public static JsonElement RequireObject(JsonElement arguments)
        {
            if (arguments.ValueKind != JsonValueKind.Object)
                throw new ArgumentException("Tool arguments must be a JSON object.", nameof(arguments));
            return arguments;
        }

        public static string RequiredString(JsonElement arguments, string propertyName, bool allowEmpty = false)
        {
            if (!arguments.TryGetProperty(propertyName, out JsonElement value) || value.ValueKind != JsonValueKind.String)
                throw new ArgumentException($"Missing string argument '{propertyName}'.", nameof(arguments));
            string? result = value.GetString();
            if (result is null || (!allowEmpty && string.IsNullOrWhiteSpace(result)))
                throw new ArgumentException($"Argument '{propertyName}' cannot be empty.", nameof(arguments));
            return result;
        }

        public static string? OptionalString(JsonElement arguments, string propertyName)
        {
            if (!arguments.TryGetProperty(propertyName, out JsonElement value) || value.ValueKind == JsonValueKind.Null)
                return null;
            if (value.ValueKind != JsonValueKind.String)
                throw new ArgumentException($"Argument '{propertyName}' must be a string.", nameof(arguments));
            return value.GetString();
        }

        public static bool? OptionalBoolean(JsonElement arguments, string propertyName)
        {
            if (!arguments.TryGetProperty(propertyName, out JsonElement value) || value.ValueKind == JsonValueKind.Null)
                return null;
            return value.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => throw new ArgumentException($"Argument '{propertyName}' must be a boolean.", nameof(arguments))
            };
        }
    }

    internal sealed record ResolvedPath(string FullPath, string Root);
    internal sealed record DirectoryCreationPlan(string FullPath, IReadOnlyList<string> MissingDirectories);
}