using System.Text.Json;
using LAP.Agent;
using LAP.Core.Chat;

namespace LAP.Storage.Tests;

/// <summary>
/// Проверяет разделение результата инструмента: Content (лимит контекста модели)
/// и FullContent (полный результат для истории Agent).
/// </summary>
public class AgentFullResultTests
{
    private const string Marker = "...[tool result truncated]";
    private const int Limit = 100;

    private sealed class FixedResultTool(string result) : IAgentTool
    {
        public AgentToolDefinition Definition => new("long_text", "Returns fixed text.", "{\"type\":\"object\"}");

        public Task<string> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken = default) =>
            Task.FromResult(result);
    }

    private sealed class ThrowingTool : IAgentTool
    {
        public AgentToolDefinition Definition => new("broken_text", "Always fails.", "{\"type\":\"object\"}");

        public Task<string> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Tool failed.");
    }

    private sealed class ScriptedModelClient : IAgentModelClient
    {
        public List<AgentModelRequest> Requests { get; } = new();

        public Task<AgentModelResponse> GenerateAsync(
            AgentModelRequest request,
            CancellationToken cancellationToken = default)
        {
            Requests.Add(request);

            return Task.FromResult(Requests.Count == 1
                ? new AgentModelResponse(null, new[] { new AgentToolCall("call-1", "long_text", "{}") })
                : new AgentModelResponse("done"));
        }
    }

    private static AgentToolExecutor CreateExecutor(IAgentTool tool, int limit = Limit) =>
        new(
            new AgentToolRegistry(new[] { tool }),
            new AgentToolPermissionPolicy(defaultPermission: AgentToolPermission.Allow),
            maxResultCharacters: limit);

    private static string LongResult() => string.Concat(Enumerable.Repeat("0123456789", 50));

    [Fact]
    public async Task SmallResult_KeepsSameTextInBothVersions()
    {
        AgentToolExecutor executor = CreateExecutor(new FixedResultTool("small result"));

        AgentToolResult result = await executor.ExecuteAsync(new AgentToolCall("call-1", "long_text", "{}"));

        Assert.True(result.IsSuccess);
        Assert.Equal("small result", result.Content);
        Assert.Equal("small result", result.FullContent);
    }

    [Fact]
    public async Task BigResult_ContextVersionLimitedAndFullVersionKept()
    {
        string full = LongResult();
        AgentToolExecutor executor = CreateExecutor(new FixedResultTool(full));

        AgentToolResult result = await executor.ExecuteAsync(new AgentToolCall("call-1", "long_text", "{}"));

        Assert.Equal(Limit, result.Content.Length);
        Assert.EndsWith(Marker, result.Content);
        Assert.Equal(full, result.FullContent);
    }

    [Fact]
    public void BigResult_SurvivesAgentHistoryJson()
    {
        string full = LongResult();
        Guid userId = Guid.NewGuid();
        ChatMessage[] chat = { new(ChatRole.User, "go", Id: userId), new(ChatRole.Assistant, "done") };
        var history = new List<AgentMessage>
        {
            new(AgentMessageRole.User, "go"),
            new(
                AgentMessageRole.Assistant,
                null,
                ToolCalls: new[] { new AgentToolCall("call-1", "long_text", "{}") }),
            new(
                AgentMessageRole.Tool,
                full[..(Limit - Marker.Length)] + Marker,
                Name: "long_text",
                ToolCallId: "call-1",
                IsSuccess: true,
                FullContent: full),
            new(AgentMessageRole.Assistant, "done")
        };

        string json = AgentHistoryDocument.CreateJson(history, chat);
        List<AgentMessage> restored = AgentHistoryDocument.Restore(chat, json);

        AgentMessage tool = Assert.Single(restored, message => message.Role == AgentMessageRole.Tool);
        Assert.Equal(full, tool.FullContent);
        Assert.EndsWith(Marker, tool.Content);
    }

    [Fact]
    public async Task FailedResult_KeepsStatusInBothVersions()
    {
        AgentToolExecutor executor = CreateExecutor(new ThrowingTool());

        AgentToolResult result = await executor.ExecuteAsync(new AgentToolCall("call-1", "broken_text", "{}"));

        Assert.False(result.IsSuccess);
        Assert.Equal("Tool execution failed.", result.Content);
        Assert.Equal("Tool execution failed.", result.FullContent);

        Guid userId = Guid.NewGuid();
        ChatMessage[] chat = { new(ChatRole.User, "go", Id: userId), new(ChatRole.Assistant, "done") };
        var history = new List<AgentMessage>
        {
            new(AgentMessageRole.User, "go"),
            new(
                AgentMessageRole.Assistant,
                null,
                ToolCalls: new[] { new AgentToolCall("call-1", "broken_text", "{}") }),
            new(
                AgentMessageRole.Tool,
                result.Content,
                Name: result.ToolName,
                ToolCallId: result.ToolCallId,
                IsSuccess: result.IsSuccess,
                FullContent: result.FullContent),
            new(AgentMessageRole.Assistant, "done")
        };

        string json = AgentHistoryDocument.CreateJson(history, chat);
        List<AgentMessage> restored = AgentHistoryDocument.Restore(chat, json);

        AgentMessage tool = Assert.Single(restored, message => message.Role == AgentMessageRole.Tool);
        Assert.False(tool.IsSuccess);
        Assert.Equal("Tool execution failed.", tool.FullContent);
    }

    [Fact]
    public async Task Orchestrator_SendsLimitedResultToModelAndKeepsFullResult()
    {
        string full = LongResult();
        var modelClient = new ScriptedModelClient();
        var orchestrator = new AgentOrchestrator(
            modelClient,
            CreateExecutor(new FixedResultTool(full)));

        AgentRunResult run = await orchestrator.RunAsync("go");

        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal(2, modelClient.Requests.Count);

        AgentMessage toolMessage = Assert.Single(
            modelClient.Requests[1].Messages,
            message => message.Role == AgentMessageRole.Tool);
        Assert.Equal(Limit, toolMessage.Content?.Length);
        Assert.EndsWith(Marker, toolMessage.Content);
        Assert.Equal(full, toolMessage.FullContent);

        AgentToolResult toolResult = Assert.Single(run.ToolResults);
        Assert.Equal(full, toolResult.FullContent);
    }

    [Fact]
    public void Restore_JsonWithoutFullContentStillWorks()
    {
        Guid userId = Guid.NewGuid();
        ChatMessage[] chat = { new(ChatRole.User, "go", Id: userId), new(ChatRole.Assistant, "done") };
        string json = JsonSerializer.Serialize(
            new AgentHistoryDocument(
                AgentHistoryDocument.CurrentVersion,
                new[]
                {
                    new AgentHistoryFragment(
                        userId,
                        new[]
                        {
                            new AgentMessage(
                                AgentMessageRole.Assistant,
                                null,
                                ToolCalls: new[] { new AgentToolCall("call-1", "long_text", "{}") }),
                            new AgentMessage(
                                AgentMessageRole.Tool,
                                "old limited text",
                                Name: "long_text",
                                ToolCallId: "call-1",
                                IsSuccess: true)
                        })
                }));

        List<AgentMessage> restored = AgentHistoryDocument.Restore(chat, json);

        AgentMessage tool = Assert.Single(restored, message => message.Role == AgentMessageRole.Tool);
        Assert.Equal("old limited text", tool.Content);
        Assert.Null(tool.FullContent);
    }
}
