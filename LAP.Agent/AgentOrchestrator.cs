namespace LAP.Agent;

/// <summary>Runs a sequential model/tool loop without depending on LAP UI, storage, or provider code.</summary>
public sealed class AgentOrchestrator
{
    private readonly IAgentModelClient _modelClient;
    private readonly AgentToolExecutor _toolExecutor;
    private readonly AgentOrchestratorOptions _options;
    private readonly AgentContextLimiter? _contextLimiter;

    public AgentOrchestrator(
        IAgentModelClient modelClient,
        AgentToolExecutor toolExecutor,
        AgentOrchestratorOptions? options = null,
        AgentContextLimiter? contextLimiter = null)
    {
        _modelClient = modelClient ?? throw new ArgumentNullException(nameof(modelClient));
        _toolExecutor = toolExecutor ?? throw new ArgumentNullException(nameof(toolExecutor));
        _options = options ?? new AgentOrchestratorOptions();
        _contextLimiter = contextLimiter;

        if (_options.MaxIterations <= 0)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxIterations must be greater than zero.");
        if (_options.MaxToolCalls <= 0)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxToolCalls must be greater than zero.");
    }

    /// <summary>
    /// Runs a task. On the final allowed model turn, requested tools are executed and returned,
    /// but the orchestrator does not make an additional model request to summarize them.
    /// On cancellation returns AgentRunStatus.Cancelled with the valid partial history collected so far.
    /// </summary>
    /// <param name="onToolStarted">Вызывается перед выполнением инструмента: UI показывает его как выполняющийся.</param>
    /// <param name="onToolFinished">Вызывается сразу после выполнения инструмента: UI получает результат.</param>
    public async Task<AgentRunResult> RunAsync(
        string task,
        IReadOnlyList<AgentMessage>? priorMessages = null,
        CancellationToken cancellationToken = default,
        Action<AgentToolCall>? onToolStarted = null,
        Action<AgentToolResult>? onToolFinished = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(task);

        var messages = priorMessages is null
            ? new List<AgentMessage>()
            : new List<AgentMessage>(priorMessages);
        messages.Add(new AgentMessage(AgentMessageRole.User, task));

        var toolResults = new List<AgentToolResult>();
        int totalToolCalls = 0;
        int totalPredictedTokens = 0;
        double totalPredictedMilliseconds = 0;
        double lastPredictedPerSecond = 0;

        // Средняя скорость за весь запуск: все сгенерированные токены / всё время генерации.
        AgentModelTimings? TotalTimings()
        {
            if (totalPredictedTokens <= 0 && lastPredictedPerSecond <= 0)
                return null;
            double perSecond = totalPredictedTokens > 0 && totalPredictedMilliseconds > 0
                ? totalPredictedTokens * 1000.0 / totalPredictedMilliseconds
                : lastPredictedPerSecond;
            return new AgentModelTimings(totalPredictedTokens, totalPredictedMilliseconds, perSecond);
        }

        for (int iteration = 1; iteration <= _options.MaxIterations; iteration++)
        {
            if (cancellationToken.IsCancellationRequested)
                return CreateCancelledResult(iteration, messages, toolResults);

            IReadOnlyList<AgentToolDefinition> availableTools = _toolExecutor.GetAvailableTools();
            if (_contextLimiter is not null)
            {
                AgentContextLimitResult limitResult = _contextLimiter.Limit(messages, availableTools);
                if (!limitResult.IsWithinBudget)
                {
                    return CreateResult(
                        AgentRunStatus.Failed,
                        null,
                        iteration,
                        messages,
                        toolResults,
                        $"Agent context exceeds the available model budget: estimated minimum " +
                        $"{limitResult.EstimatedPromptTokens} tokens, available {limitResult.AvailablePromptTokens}.");
                }

                // Заменяем локальную историю обрезанной: удалённые старые ходы не возвращаются
                // в контекст и не сохраняются как часть нового результата.
                messages = new List<AgentMessage>(limitResult.Messages);
            }

            AgentModelResponse response;
            try
            {
                response = await _modelClient.GenerateAsync(
                    new AgentModelRequest(messages.ToArray(), availableTools),
                    cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return CreateCancelledResult(iteration, messages, toolResults);
            }
            catch (Exception exception)
            {
                return CreateResult(
                    AgentRunStatus.Failed,
                    null,
                    iteration,
                    messages,
                    toolResults,
                    $"Model request failed: {exception.Message}");
            }

            if (response is null)
            {
                return CreateResult(
                    AgentRunStatus.Failed,
                    null,
                    iteration,
                    messages,
                    toolResults,
                    "Model returned no response.");
            }

            if (response.Timings is { } stepTimings)
            {
                if (stepTimings.PredictedTokens > 0)
                    totalPredictedTokens += stepTimings.PredictedTokens;
                if (stepTimings.PredictedMilliseconds > 0)
                    totalPredictedMilliseconds += stepTimings.PredictedMilliseconds;
                if (stepTimings.PredictedPerSecond > 0)
                    lastPredictedPerSecond = stepTimings.PredictedPerSecond;
            }

            IReadOnlyList<AgentToolCall> calls = response.ToolCalls ?? Array.Empty<AgentToolCall>();
            if (calls.Count == 0)
            {
                if (string.IsNullOrWhiteSpace(response.Content))
                {
                    return CreateResult(
                        AgentRunStatus.Failed,
                        null,
                        iteration,
                        messages,
                        toolResults,
                        "Model returned neither text nor tool calls.");
                }

                messages.Add(new AgentMessage(AgentMessageRole.Assistant, response.Content));
                return CreateResult(
                    AgentRunStatus.Completed,
                    response.Content,
                    iteration,
                    messages,
                    toolResults,
                    timings: TotalTimings());
            }

            messages.Add(new AgentMessage(
                AgentMessageRole.Assistant,
                response.Content,
                ToolCalls: calls));

            for (int callIndex = 0; callIndex < calls.Count; callIndex++)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    AppendCancelledToolResults(calls, callIndex, toolResults, messages);
                    return CreateCancelledResult(iteration, messages, toolResults);
                }

                AgentToolCall? call = calls[callIndex];
                AgentToolResult result;
                if (call is null)
                {
                    result = new AgentToolResult(string.Empty, string.Empty, false, "Model returned an empty tool call.");
                }
                else if (totalToolCalls >= _options.MaxToolCalls)
                {
                    result = new AgentToolResult(call.Id, call.Name, false, "Maximum tool-call limit reached.");
                }
                else
                {
                    totalToolCalls++;
                    try
                    {
                        // Уведомление до выполнения: чат показывает шаг как «выполняется».
                        onToolStarted?.Invoke(call);
                        result = await _toolExecutor.ExecuteAsync(call, cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        // Завершаем группу tool_calls: текущий и оставшиеся вызовы получают
                        // результаты об отмене, чтобы не оставить Assistant(tool_calls) без Tool-ответов.
                        AppendCancelledToolResults(calls, callIndex, toolResults, messages);
                        return CreateCancelledResult(iteration, messages, toolResults);
                    }
                    catch (Exception)
                    {
                        result = new AgentToolResult(call.Id, call.Name, false, "Tool execution failed unexpectedly.");
                    }

                    onToolFinished?.Invoke(result);
                }

                toolResults.Add(result);
                messages.Add(new AgentMessage(
                    AgentMessageRole.Tool,
                    result.Content,
                    Name: result.ToolName,
                    ToolCallId: result.ToolCallId,
                    IsSuccess: result.IsSuccess,
                    FullContent: result.FullContent));
            }

            if (cancellationToken.IsCancellationRequested)
                return CreateCancelledResult(iteration, messages, toolResults);
        }

        return CreateResult(
            AgentRunStatus.IterationLimitReached,
            null,
            _options.MaxIterations,
            messages,
            toolResults,
            "Maximum model-iteration limit reached before a final text response.",
            TotalTimings());
    }

    private static void AppendCancelledToolResults(
        IReadOnlyList<AgentToolCall> calls,
        int startIndex,
        List<AgentToolResult> toolResults,
        List<AgentMessage> messages)
    {
        for (int index = startIndex; index < calls.Count; index++)
        {
            AgentToolCall? call = calls[index];
            AgentToolResult result = call is null
                ? new AgentToolResult(string.Empty, string.Empty, false, "Tool execution was cancelled.")
                : new AgentToolResult(call.Id, call.Name, false, "Tool execution was cancelled.");

            toolResults.Add(result);
            messages.Add(new AgentMessage(
                AgentMessageRole.Tool,
                result.Content,
                Name: result.ToolName,
                ToolCallId: result.ToolCallId,
                IsSuccess: result.IsSuccess));
        }
    }

    private static AgentRunResult CreateCancelledResult(
        int iterations,
        List<AgentMessage> messages,
        List<AgentToolResult> toolResults) =>
        CreateResult(
            AgentRunStatus.Cancelled,
            null,
            iterations,
            messages,
            toolResults,
            "Agent run was cancelled.");

    private static AgentRunResult CreateResult(
        AgentRunStatus status,
        string? finalAnswer,
        int iterations,
        List<AgentMessage> messages,
        List<AgentToolResult> toolResults,
        string? error = null,
        AgentModelTimings? timings = null) =>
        new(status, finalAnswer, iterations, messages.ToArray(), toolResults.ToArray(), error, timings);
}
