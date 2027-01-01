using LAP.Agent;

namespace LAP.APP.Services;

/// <summary>
/// Пользовательская настройка «авторазрешение»: запрос подтверждения не показывается.
/// Запреты политики (Deny) сохраняются: инструмент, запрещённый правилами, не выполняется.
/// </summary>
internal sealed class AutoApproveAgentPermissionPolicy : IAgentPermissionPolicy, IAgentToolCallPermissionPolicy
{
    private readonly IAgentPermissionPolicy _inner;
    private readonly Func<bool> _isEnabled;

    public AutoApproveAgentPermissionPolicy(IAgentPermissionPolicy inner, Func<bool> isEnabled)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _isEnabled = isEnabled ?? throw new ArgumentNullException(nameof(isEnabled));
    }

    public AgentToolPermission GetPermission(string toolName) =>
        AutoApprove(_inner.GetPermission(toolName));

    public AgentToolPermission GetPermission(AgentToolDefinition tool, AgentToolCall call) =>
        AutoApprove(_inner is IAgentToolCallPermissionPolicy callPolicy
            ? callPolicy.GetPermission(tool, call)
            : GetPermission(tool.Name));

    private AgentToolPermission AutoApprove(AgentToolPermission permission) =>
        permission == AgentToolPermission.RequireApproval && _isEnabled()
            ? AgentToolPermission.Allow
            : permission;
}
