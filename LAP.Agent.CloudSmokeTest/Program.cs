using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using LAP.Agent;
using LAP.Models.Engines.Api;

internal static class Program
{
    private static async Task<int> Main()
    {
        Console.WriteLine("LAP Agent Cloud Tool Calling smoke test");
        Console.WriteLine("Values are used for this run only; the API key is not displayed or saved.\n");

        string baseUrl = ReadRequired("Cloud Base URL");
        string modelId = ReadRequired("Cloud Model ID");
        string apiKey = ReadSecret("Cloud API Key (hidden input)");
        int maxOutputTokens = ReadMaxOutputTokens();

        using var cancellation = new CancellationTokenSource();
        ConsoleCancelEventHandler cancelHandler = (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            cancellation.Cancel();
        };
        Console.CancelKeyPress += cancelHandler;

        try
        {
            using var httpClient = new HttpClient { Timeout = TimeSpan.FromMinutes(3) };
            var modelClient = new OpenAiCompatibleCloudAgentModelClient(
                httpClient,
                baseUrl,
                modelId,
                apiKey,
                maxOutputTokens);

            var systemInfoTool = new GetSystemInfoTool();
            var registry = new AgentToolRegistry([systemInfoTool]);
            var permissions = new AgentToolPermissionPolicy(
                new Dictionary<string, AgentToolPermission>(StringComparer.OrdinalIgnoreCase)
                {
                    [systemInfoTool.Definition.Name] = AgentToolPermission.Allow
                });
            var executor = new AgentToolExecutor(registry, permissions, maxResultCharacters: 1024);
            var orchestrator = new AgentOrchestrator(
                modelClient,
                executor,
                new AgentOrchestratorOptions { MaxIterations = 3, MaxToolCalls = 2 });

            var priorMessages = new[]
            {
                new AgentMessage(
                    AgentMessageRole.System,
                    "This is a tool-calling smoke test. Call GetSystemInfo exactly once. " +
                    "Use only its returned values; do not invent system information.")
            };

            AgentRunResult result = await orchestrator.RunAsync(
                "Report the test system name, version, and status returned by GetSystemInfo.",
                priorMessages,
                cancellation.Token);

            if (result.Status == AgentRunStatus.Cancelled)
            {
                Console.WriteLine("\nSmoke test cancelled.");
                return 130;
            }

            Console.WriteLine($"\nAgent status: {result.Status}");
            foreach (AgentToolResult toolResult in result.ToolResults)
            {
                Console.WriteLine($"Tool {toolResult.ToolName} (success={toolResult.IsSuccess}):");
                Console.WriteLine(toolResult.Content);
            }

            if (!string.IsNullOrWhiteSpace(result.FinalAnswer))
            {
                Console.WriteLine("\nFinal answer:");
                Console.WriteLine(result.FinalAnswer);
            }

            if (!string.IsNullOrWhiteSpace(result.Error))
                Console.Error.WriteLine($"Agent error: {result.Error}");

            bool toolWasCalled = result.ToolResults.Any(toolResult =>
                string.Equals(toolResult.ToolName, systemInfoTool.Definition.Name, StringComparison.OrdinalIgnoreCase) &&
                toolResult.IsSuccess);

            if (!toolWasCalled)
            {
                Console.Error.WriteLine(
                    "The tool call was not confirmed. Check provider/model Tool Calling support and the API response.");
                return 2;
            }

            return result.Status == AgentRunStatus.Completed ? 0 : 3;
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

    private static string ReadSecret(string label)
    {
        Console.Write($"{label}: ");
        var value = new StringBuilder();
        while (true)
        {
            ConsoleKeyInfo key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter)
                break;
            if (key.Key == ConsoleKey.Backspace)
            {
                if (value.Length > 0)
                    value.Length--;
                continue;
            }
            if (!char.IsControl(key.KeyChar))
                value.Append(key.KeyChar);
        }
        Console.WriteLine();

        if (value.Length == 0)
            throw new InvalidOperationException("An API key is required.");
        return value.ToString();
    }

    private static int ReadMaxOutputTokens()
    {
        Console.Write("CloudMaxOutputTokens [256]: ");
        string? value = Console.ReadLine();
        if (string.IsNullOrWhiteSpace(value))
            return 256;
        if (int.TryParse(value, out int tokens) && tokens > 0)
            return tokens;
        throw new ArgumentOutOfRangeException(nameof(value), "Token limit must be a positive integer.");
    }

    private sealed class GetSystemInfoTool : IAgentTool
    {
        private const string ParametersSchema =
            "{\"type\":\"object\",\"properties\":{},\"additionalProperties\":false}";

        public AgentToolDefinition Definition { get; } = new(
            "GetSystemInfo",
            "Returns fixed, non-sensitive test system information.",
            ParametersSchema);

        public Task<string> ExecuteAsync(
            JsonElement arguments,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (arguments.ValueKind != JsonValueKind.Object || arguments.EnumerateObject().Any())
                throw new ArgumentException("GetSystemInfo expects an empty JSON object.", nameof(arguments));

            string result = JsonSerializer.Serialize(new SystemInfo(
                "LAP Test Environment",
                "1.0",
                "Operational"));
            return Task.FromResult(result);
        }

        private sealed record SystemInfo(
            [property: JsonPropertyName("SystemName")] string SystemName,
            [property: JsonPropertyName("Version")] string Version,
            [property: JsonPropertyName("Status")] string Status);
    }
}
