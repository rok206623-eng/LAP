using System.Text.Json;

namespace LAP.Agent;

/// <summary>Immutable name-indexed registry of available tools.</summary>
public sealed class AgentToolRegistry
{
    private readonly Dictionary<string, IAgentTool> _tools;
    private readonly IReadOnlyList<IAgentTool> _toolList;

    public AgentToolRegistry(IEnumerable<IAgentTool> tools)
    {
        ArgumentNullException.ThrowIfNull(tools);

        _tools = new Dictionary<string, IAgentTool>(StringComparer.OrdinalIgnoreCase);
        foreach (IAgentTool tool in tools)
        {
            ArgumentNullException.ThrowIfNull(tool);
            AgentToolDefinition definition = tool.Definition
                ?? throw new ArgumentException("A tool must provide a definition.", nameof(tools));

            ArgumentException.ThrowIfNullOrWhiteSpace(definition.Name);
            ArgumentException.ThrowIfNullOrWhiteSpace(definition.Description);
            ArgumentException.ThrowIfNullOrWhiteSpace(definition.ParametersJsonSchema);

            using JsonDocument schema = JsonDocument.Parse(definition.ParametersJsonSchema);
            if (schema.RootElement.ValueKind != JsonValueKind.Object)
                throw new ArgumentException("Tool parameter schema must be a JSON object.", nameof(tools));

            if (!_tools.TryAdd(definition.Name, tool))
                throw new ArgumentException($"Duplicate tool name: '{definition.Name}'.", nameof(tools));
        }

        _toolList = Array.AsReadOnly(_tools.Values.ToArray());
    }

    public IReadOnlyList<IAgentTool> Tools => _toolList;

    public bool TryGetTool(string name, out IAgentTool? tool)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            tool = null;
            return false;
        }

        return _tools.TryGetValue(name, out tool);
    }
}

/// <summary>Simple configurable permission policy. Unlisted tools use the default, which is deny.</summary>
public sealed class AgentToolPermissionPolicy : IAgentPermissionPolicy
{
    private readonly AgentToolPermission _defaultPermission;
    private readonly IReadOnlyDictionary<string, AgentToolPermission> _overrides;

    public AgentToolPermissionPolicy(
        IReadOnlyDictionary<string, AgentToolPermission>? overrides = null,
        AgentToolPermission defaultPermission = AgentToolPermission.Deny)
    {
        ValidatePermission(defaultPermission);
        _defaultPermission = defaultPermission;

        var copy = new Dictionary<string, AgentToolPermission>(StringComparer.OrdinalIgnoreCase);
        if (overrides is not null)
        {
            foreach ((string name, AgentToolPermission permission) in overrides)
            {
                ArgumentException.ThrowIfNullOrWhiteSpace(name);
                ValidatePermission(permission);
                copy[name] = permission;
            }
        }

        _overrides = copy;
    }

    public AgentToolPermission GetPermission(string toolName)
    {
        if (string.IsNullOrWhiteSpace(toolName))
            return AgentToolPermission.Deny;

        return _overrides.TryGetValue(toolName, out AgentToolPermission permission)
            ? permission
            : _defaultPermission;
    }

    private static void ValidatePermission(AgentToolPermission permission)
    {
        if (!Enum.IsDefined(permission))
            throw new ArgumentOutOfRangeException(nameof(permission));
    }
}

/// <summary>Central permission gate, argument parser, error boundary, and result-size limiter.</summary>
public sealed class AgentToolExecutor
{
    private const string TruncationMarker = "...[tool result truncated]";
    private readonly AgentToolRegistry _registry;
    private readonly IAgentPermissionPolicy _permissionPolicy;
    private readonly IAgentApprovalService? _approvalService;
    private readonly int _maxResultCharacters;

    public AgentToolExecutor(
        AgentToolRegistry registry,
        IAgentPermissionPolicy permissionPolicy,
        IAgentApprovalService? approvalService = null,
        int maxResultCharacters = 16_000)
    {
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _permissionPolicy = permissionPolicy ?? throw new ArgumentNullException(nameof(permissionPolicy));
        _approvalService = approvalService;
        if (maxResultCharacters <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxResultCharacters));
        _maxResultCharacters = maxResultCharacters;
    }

    /// <summary>Returns tools that are not explicitly denied by the current policy.</summary>
    public IReadOnlyList<AgentToolDefinition> GetAvailableTools() =>
        _registry.Tools
            .Where(tool => _permissionPolicy.GetPermission(tool.Definition.Name) != AgentToolPermission.Deny)
            .Select(tool => tool.Definition)
            .ToArray();

    public async Task<AgentToolResult> ExecuteAsync(
        AgentToolCall call,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(call);
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(call.Id))
            return Failure(call, "Tool call id is missing.");
        if (string.IsNullOrWhiteSpace(call.Name))
            return Failure(call, "Tool name is missing.");
        if (!_registry.TryGetTool(call.Name, out IAgentTool? tool) || tool is null)
            return Failure(call, $"Unknown tool '{call.Name}'.");

        try
        {
            AgentToolPermission permission = _permissionPolicy.GetPermission(tool.Definition.Name);
            if (permission == AgentToolPermission.Deny)
                return Failure(call, "Tool execution is denied by policy.");

            bool isApproved = false;
            if (permission == AgentToolPermission.RequireApproval)
            {
                AgentToolResult? approvalFailure = await RequestApprovalAsync(tool, call, cancellationToken).ConfigureAwait(false);
                if (approvalFailure is not null)
                    return approvalFailure;
                isApproved = true;
            }

            using JsonDocument arguments = JsonDocument.Parse(call.ArgumentsJson);
            if (arguments.RootElement.ValueKind != JsonValueKind.Object)
                return Failure(call, "Tool arguments must be a JSON object.");

            if (_permissionPolicy is IAgentToolCallPermissionPolicy callPolicy)
            {
                AgentToolPermission callPermission = callPolicy.GetPermission(tool.Definition, call);
                if (callPermission == AgentToolPermission.Deny)
                    return Failure(call, "Tool execution is denied by policy.");

                if (callPermission == AgentToolPermission.RequireApproval && !isApproved)
                {
                    AgentToolResult? approvalFailure = await RequestApprovalAsync(tool, call, cancellationToken).ConfigureAwait(false);
                    if (approvalFailure is not null)
                        return approvalFailure;
                }
            }

            string content = await tool.ExecuteAsync(
                arguments.RootElement,
                cancellationToken).ConfigureAwait(false);

            return Success(call, content ?? string.Empty);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (JsonException)
        {
            return Failure(call, "Tool arguments are not valid JSON.");
        }
        catch (ArgumentException exception)
        {
            return Failure(call, $"Invalid tool arguments: {exception.Message}");
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or NotSupportedException or System.Security.SecurityException)
        {
            // Понятная причина (файл вне разрешённых папок, нет файла, лимит размера,
            // файл изменён) должна дойти до модели, иначе она повторяет те же вызовы.
            return Failure(call, $"Tool execution failed: {exception.Message}");
        }
        catch (Exception)
        {
            return Failure(call, "Tool execution failed.");
        }
    }

    private async Task<AgentToolResult?> RequestApprovalAsync(
        IAgentTool tool,
        AgentToolCall call,
        CancellationToken cancellationToken)
    {
        if (_approvalService is null)
            return Failure(call, "Tool requires approval, but no approval service is available.");

        bool approved = await _approvalService.RequestApprovalAsync(
            new AgentToolApprovalRequest(tool.Definition, call),
            cancellationToken).ConfigureAwait(false);

        return approved ? null : Failure(call, "Tool execution was not approved.");
    }

    // Результат отдаётся в двух версиях: Content — ограниченная (для контекста модели),
    // FullContent — полная (для истории Agent и подробностей в чате).
    private AgentToolResult Success(AgentToolCall call, string content) =>
        new(call.Id, call.Name, true, Limit(content), content);

    private AgentToolResult Failure(AgentToolCall call, string content) =>
        new(call.Id ?? string.Empty, call.Name ?? string.Empty, false, Limit(content), content);

    private string Limit(string content)
    {
        if (content.Length <= _maxResultCharacters)
            return content;

        if (_maxResultCharacters <= TruncationMarker.Length)
            return content[.._maxResultCharacters];

        int prefixLength = _maxResultCharacters - TruncationMarker.Length;
        return content[..prefixLength] + TruncationMarker;
    }
}
