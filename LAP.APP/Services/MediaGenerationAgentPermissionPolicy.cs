using LAP.Agent;

namespace LAP.APP.Services;

/// <summary>
/// Разрешает инструменты генерации медиа (изображения, апскейл, музыку),
/// не ослабляя остальные ограничения базовой политики инструментов Agent.
/// </summary>
internal sealed class MediaGenerationAgentPermissionPolicy
    : IAgentPermissionPolicy, IAgentToolCallPermissionPolicy
{
    private readonly IAgentPermissionPolicy _basePolicy;

    public MediaGenerationAgentPermissionPolicy(IAgentPermissionPolicy basePolicy)
    {
        _basePolicy = basePolicy ?? throw new ArgumentNullException(nameof(basePolicy));
    }

    public AgentToolPermission GetPermission(string toolName)
    {
        if (IsAllowedMediaTool(toolName))
            return AgentToolPermission.Allow;

        return _basePolicy.GetPermission(toolName);
    }

    public AgentToolPermission GetPermission(AgentToolDefinition tool, AgentToolCall call)
    {
        ArgumentNullException.ThrowIfNull(tool);
        ArgumentNullException.ThrowIfNull(call);

        if (IsAllowedMediaTool(tool.Name))
            return AgentToolPermission.Allow;

        if (_basePolicy is IAgentToolCallPermissionPolicy callPolicy)
            return callPolicy.GetPermission(tool, call);

        return _basePolicy.GetPermission(tool.Name);
    }

    private static bool IsAllowedMediaTool(string toolName) =>
        string.Equals(toolName, ImageGenerationTool.ToolName, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(toolName, UpscaleImageTool.ToolName, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(toolName, MusicGenerationTool.ToolName, StringComparison.OrdinalIgnoreCase);
}
