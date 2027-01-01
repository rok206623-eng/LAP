using System.Text.Json;
using LAP.Agent;

namespace LAP.Storage.Tests;

/// <summary>
/// Проверяет callback-события живого отображения шагов: начало и завершение
/// каждого вызова приходят в правильном порядке, ошибки и отмена не теряются.
/// </summary>
public class AgentToolProgressTests
{
    private sealed class FixedTool : IAgentTool
    {
        public AgentToolDefinition Definition => new("fixed_text", "Returns fixed text.", "{\"type\":\"object\"}");

        public Task<string> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken = default) =>
            Task.FromResult("ok");
    }

    private sealed class ThrowingTool : IAgentTool
    {
        public AgentToolDefinition Definition => new("broken_text", "Always fails.", "{\"type\":\"object\"}");

        public Task<string> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Tool failed.");
    }

    /// <summary>Инструмент, который действительно работает несколько секунд.</summary>
    private sealed class SlowTool : IAgentTool
    {
        public const int DelayMilliseconds = 2_500;

        public AgentToolDefinition Definition => new("slow_text", "Returns text after a delay.", "{\"type\":\"object\"}");

        public async Task<string> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken = default)
        {
            await Task.Delay(DelayMilliseconds, cancellationToken);
            return "slow result";
        }
    }

    private sealed class CancellingTool : IAgentTool
    {
        private readonly CancellationTokenSource _cancellation;

        public CancellingTool(CancellationTokenSource cancellation) => _cancellation = cancellation;

        public AgentToolDefinition Definition => new("slow_text", "Cancels the run.", "{\"type\":\"object\"}");

        public Task<string> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken = default)
        {
            _cancellation.Cancel();
            throw new OperationCanceledException(_cancellation.Token);
        }
    }

    /// <summary>Первый запрос возвращает calls, второй — финальный текст.</summary>
    private sealed class ScriptedModelClient : IAgentModelClient
    {
        private readonly AgentToolCall[] _calls;

        public ScriptedModelClient(AgentToolCall[] calls) => _calls = calls;

        public int Requests { get; private set; }

        public Task<AgentModelResponse> GenerateAsync(
            AgentModelRequest request,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(++Requests == 1
                ? new AgentModelResponse(null, _calls)
                : new AgentModelResponse("done"));
    }

    private static AgentToolExecutor CreateExecutor(IAgentTool tool) =>
        new(
            new AgentToolRegistry(new[] { tool }),
            new AgentToolPermissionPolicy(defaultPermission: AgentToolPermission.Allow));

    private static AgentToolCall[] TwoCalls() =>
        new[]
        {
            new AgentToolCall("call-1", "fixed_text", "{}"),
            new AgentToolCall("call-2", "fixed_text", "{}")
        };

    [Fact]
    public async Task SequentialTools_ReportStartThenFinishInOrder()
    {
        var started = new List<string>();
        var finished = new List<AgentToolResult>();
        var orchestrator = new AgentOrchestrator(
            new ScriptedModelClient(TwoCalls()),
            CreateExecutor(new FixedTool()));

        AgentRunResult run = await orchestrator.RunAsync(
            "go",
            onToolStarted: call => started.Add(call.Id),
            onToolFinished: result => finished.Add(result));

        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal(new[] { "call-1", "call-2" }, started);
        Assert.Equal(new[] { "call-1", "call-2" }, finished.Select(result => result.ToolCallId));
        Assert.All(finished, result => Assert.True(result.IsSuccess));
    }

    [Fact]
    public async Task FailingTool_ReportsStartAndFailedFinish()
    {
        var started = new List<string>();
        var finished = new List<AgentToolResult>();
        var orchestrator = new AgentOrchestrator(
            new ScriptedModelClient(new[] { new AgentToolCall("call-1", "broken_text", "{}") }),
            CreateExecutor(new ThrowingTool()));

        AgentRunResult run = await orchestrator.RunAsync(
            "go",
            onToolStarted: call => started.Add(call.Id),
            onToolFinished: result => finished.Add(result));

        Assert.Equal(new[] { "call-1" }, started);
        AgentToolResult result = Assert.Single(finished);
        Assert.False(result.IsSuccess);
        Assert.Equal("Tool execution failed.", result.Content);
    }

    [Fact]
    public async Task SlowTool_ReportsRunningUntilExecutionCompletes()
    {
        var startedCalls = new List<AgentToolCall>();
        var finished = new List<AgentToolResult>();
        int finishedWhenStarted = -1;
        DateTimeOffset startedAt = DateTimeOffset.MinValue;
        DateTimeOffset finishedAt = DateTimeOffset.MinValue;

        var orchestrator = new AgentOrchestrator(
            new ScriptedModelClient(new[] { new AgentToolCall("call-1", "slow_text", "{}") }),
            CreateExecutor(new SlowTool()));

        AgentRunResult run = await orchestrator.RunAsync(
            "go",
            onToolStarted: call =>
            {
                startedCalls.Add(call);
                startedAt = DateTimeOffset.UtcNow;
                // До окончания выполнения шаг не считается завершённым.
                finishedWhenStarted = finished.Count;
            },
            onToolFinished: result =>
            {
                finished.Add(result);
                finishedAt = DateTimeOffset.UtcNow;
            });

        Assert.Equal(AgentRunStatus.Completed, run.Status);

        // Старт приходит один раз, до него никаких завершений не было.
        AgentToolCall startedCall = Assert.Single(startedCalls);
        Assert.Equal("call-1", startedCall.Id);
        Assert.Equal(0, finishedWhenStarted);

        // Завершение приходит только после реального окончания ExecuteAsync.
        AgentToolResult result = Assert.Single(finished);
        Assert.Equal("call-1", result.ToolCallId);
        Assert.True(result.IsSuccess);
        Assert.Equal("slow result", result.Content);
        Assert.True(
            (finishedAt - startedAt).TotalMilliseconds >= SlowTool.DelayMilliseconds - 100,
            $"finished after {(finishedAt - startedAt).TotalMilliseconds:F0} ms");

        // В истории запуска шаг тоже появляется только с реальным результатом.
        AgentMessage toolMessage = Assert.Single(
            run.Messages,
            message => message.Role == AgentMessageRole.Tool);
        Assert.Equal("slow result", toolMessage.Content);
        Assert.True(toolMessage.IsSuccess);
    }

    [Fact]
    public async Task CancelledTool_KeepsStartedStepAndRunHistory()
    {
        using var cancellation = new CancellationTokenSource();
        var started = new List<string>();
        var finished = new List<AgentToolResult>();
        var orchestrator = new AgentOrchestrator(
            new ScriptedModelClient(new[] { new AgentToolCall("call-1", "slow_text", "{}") }),
            CreateExecutor(new CancellingTool(cancellation)));

        AgentRunResult run = await orchestrator.RunAsync(
            "go",
            cancellationToken: cancellation.Token,
            onToolStarted: call => started.Add(call.Id),
            onToolFinished: result => finished.Add(result));

        Assert.Equal(AgentRunStatus.Cancelled, run.Status);
        Assert.Equal(new[] { "call-1" }, started);
        Assert.Empty(finished);

        // Выполненный (начатый) шаг остаётся в истории запуска как отменённый.
        AgentMessage toolMessage = Assert.Single(
            run.Messages,
            message => message.Role == AgentMessageRole.Tool);
        Assert.False(toolMessage.IsSuccess);
        Assert.Equal("Tool execution was cancelled.", toolMessage.Content);
    }
}
