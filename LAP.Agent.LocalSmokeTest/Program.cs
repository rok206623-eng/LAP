using System.Text.Json;
using LAP.Agent;
using LAP.Models.Engines.Api;

internal static class Program
{
    private const string ExpectedToolResult =
        "{\"SystemName\":\"LAP Test Environment\",\"Version\":\"1.0\",\"Status\":\"Operational\"}";

    private static async Task<int> Main()
    {
        Console.WriteLine("LAP Agent Local Tool Calling smoke test");
        Console.WriteLine("GetSystemInfo returns fixed test data only; no OS information is read.\n");

        Uri serverAddress = ReadServerAddress();
        string modelId = ReadRequired("Active llama-server Model ID");
        int maxOutputTokens = ReadPositiveInt("Maximum output tokens");

        using var cancellation = new CancellationTokenSource();
        ConsoleCancelEventHandler cancelHandler = (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            cancellation.Cancel();
        };
        Console.CancelKeyPress += cancelHandler;

        try
        {
            using var httpClient = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
            var modelClient = new LlamaCppAgentModelClient(
                httpClient,
                serverAddress,
                modelId,
                maxOutputTokens);

            var systemInfoTool = new GetSystemInfoTool();
            var registry = new AgentToolRegistry([systemInfoTool]);
            var permissionPolicy = new AgentToolPermissionPolicy(
                new Dictionary<string, AgentToolPermission>(StringComparer.OrdinalIgnoreCase)
                {
                    [systemInfoTool.Definition.Name] = AgentToolPermission.Allow
                });
            var executor = new AgentToolExecutor(registry, permissionPolicy, maxResultCharacters: 1024);
            var orchestrator = new AgentOrchestrator(
                modelClient,
                executor,
                new AgentOrchestratorOptions { MaxIterations = 3, MaxToolCalls = 1 });

            var systemMessages = new[]
            {
                new AgentMessage(
                    AgentMessageRole.System,
                    "This is a local Tool Calling smoke test. Call GetSystemInfo exactly once. " +
                    "After receiving the tool result, include its exact SystemName, Version, and Status values in your final answer. " +
                    "Do not invent or infer system information.")
            };

            AgentRunResult result = await orchestrator.RunAsync(
                "Use GetSystemInfo and report the returned test system details.",
                systemMessages,
                cancellation.Token);

            if (result.Status == AgentRunStatus.Cancelled)
            {
                Console.WriteLine("\nSmoke test cancelled.");
                return 130;
            }

            PrintResult(result);
            return VerifyResult(result, systemInfoTool.Definition.Name);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            Console.WriteLine("\nSmoke test cancelled.");
            return 130;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"Smoke test failed: {exception.Message}");
            return 1;
        }
        finally
        {
            Console.CancelKeyPress -= cancelHandler;
        }
    }

    private static int VerifyResult(AgentRunResult result, string toolName)
    {
        if (result.Status != AgentRunStatus.Completed)
        {
            Console.Error.WriteLine($"FAIL: Agent did not complete successfully ({result.Status}).");
            return 1;
        }

        AgentToolCall[] calls = result.Messages
            .Where(message => message.Role == AgentMessageRole.Assistant)
            .SelectMany(message => message.ToolCalls ?? Array.Empty<AgentToolCall>())
            .Where(call => string.Equals(call.Name, toolName, StringComparison.OrdinalIgnoreCase))
            .ToArray();

        if (calls.Length != 1)
        {
            Console.Error.WriteLine(
                $"FAIL: Expected exactly one structured {toolName} tool_call; received {calls.Length}. " +
                "A plain-text response does not pass this smoke test.");
            return 2;
        }

        AgentToolCall call = calls[0];
        AgentToolResult? executedResult = result.ToolResults.SingleOrDefault(toolResult =>
            string.Equals(toolResult.ToolCallId, call.Id, StringComparison.Ordinal));
        if (executedResult is null || !executedResult.IsSuccess || executedResult.Content != ExpectedToolResult)
        {
            Console.Error.WriteLine("FAIL: The tool call was not executed successfully with the expected fixed result.");
            return 3;
        }

        int toolMessageIndex = -1;
        bool matchingToolMessageFound = false;
        for (int i = 0; i < result.Messages.Count; i++)
        {
            AgentMessage message = result.Messages[i];
            if (message.Role == AgentMessageRole.Tool &&
                string.Equals(message.ToolCallId, call.Id, StringComparison.Ordinal) &&
                message.Content == ExpectedToolResult)
            {
                toolMessageIndex = i;
                matchingToolMessageFound = true;
                break;
            }
        }

        if (!matchingToolMessageFound)
        {
            Console.Error.WriteLine("FAIL: The tool result was not present in the conversation sent back to the model.");
            return 4;
        }

        int finalAssistantIndex = -1;
        AgentMessage? finalAssistantMessage = null;
        for (int i = result.Messages.Count - 1; i > toolMessageIndex; i--)
        {
            AgentMessage message = result.Messages[i];
            if (message.Role == AgentMessageRole.Assistant &&
                (message.ToolCalls is null || message.ToolCalls.Count == 0))
            {
                finalAssistantIndex = i;
                finalAssistantMessage = message;
                break;
            }
        }

        if (finalAssistantIndex <= toolMessageIndex || result.Iterations < 2 || finalAssistantMessage is null)
        {
            Console.Error.WriteLine("FAIL: No follow-up assistant response was received after the tool result.");
            return 5;
        }

        string answer = result.FinalAnswer ?? string.Empty;
        if (!ContainsIgnoreCase(answer, "LAP Test Environment") ||
            !ContainsIgnoreCase(answer, "1.0") ||
            !ContainsIgnoreCase(answer, "Operational"))
        {
            Console.Error.WriteLine("FAIL: The final model answer did not report all values returned by GetSystemInfo.");
            return 6;
        }

        Console.WriteLine("PASS: Structured tool_call, execution, matching tool result, and follow-up answer verified.");
        return 0;
    }

    private static void PrintResult(AgentRunResult result)
    {
        Console.WriteLine($"\nAgent status: {result.Status}; model iterations: {result.Iterations}");
        foreach (AgentToolResult toolResult in result.ToolResults)
        {
            Console.WriteLine($"Tool {toolResult.ToolName} (success={toolResult.IsSuccess}, id={toolResult.ToolCallId}):");
            Console.WriteLine(toolResult.Content);
        }

        if (!string.IsNullOrWhiteSpace(result.FinalAnswer))
        {
            Console.WriteLine("\nFinal answer:");
            Console.WriteLine(result.FinalAnswer);
        }

        if (!string.IsNullOrWhiteSpace(result.Error))
            Console.Error.WriteLine($"Agent error: {result.Error}");
    }

    private static Uri ReadServerAddress()
    {
        while (true)
        {
            string value = ReadRequired("llama-server address (for example http://127.0.0.1:8080)");
            if (Uri.TryCreate(value, UriKind.Absolute, out Uri? address) &&
                (address.Scheme == Uri.UriSchemeHttp || address.Scheme == Uri.UriSchemeHttps))
            {
                return address;
            }

            Console.WriteLine("Enter an absolute HTTP(S) address.");
        }
    }

    private static string ReadRequired(string label)
    {
        while (true)
        {
            Console.Write($"{label}: ");
            string? value = Console.ReadLine()?.Trim();
            if (!string.IsNullOrWhiteSpace(value))
                return value;
            Console.WriteLine("A value is required.");
        }
    }

    private static int ReadPositiveInt(string label)
    {
        while (true)
        {
            Console.Write($"{label}: ");
            string? value = Console.ReadLine();
            if (int.TryParse(value, out int tokens) && tokens > 0)
                return tokens;
            Console.WriteLine("Enter a positive integer.");
        }
    }

    private static bool ContainsIgnoreCase(string value, string expected) =>
        value.Contains(expected, StringComparison.OrdinalIgnoreCase);

    private sealed class GetSystemInfoTool : IAgentTool
    {
        private const string ParametersSchema =
            "{\"type\":\"object\",\"properties\":{},\"additionalProperties\":false}";

        public AgentToolDefinition Definition { get; } = new(
            "GetSystemInfo",
            "Returns fixed, non-sensitive test system information. Takes no arguments.",
            ParametersSchema);

        public Task<string> ExecuteAsync(
            JsonElement arguments,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (arguments.ValueKind != JsonValueKind.Object || arguments.EnumerateObject().Any())
                throw new ArgumentException("GetSystemInfo expects an empty JSON object.", nameof(arguments));

            return Task.FromResult(ExpectedToolResult);
        }
    }
}
