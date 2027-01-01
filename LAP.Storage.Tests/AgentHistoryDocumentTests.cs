using System.Text.Json;
using LAP.Agent;
using LAP.Core.Chat;

namespace LAP.Storage.Tests;

public class AgentHistoryDocumentTests
{
    private static readonly JsonSerializerOptions Options = new() { PropertyNameCaseInsensitive = true };

    private static readonly AgentMessage SystemPrompt = new(AgentMessageRole.System, "system");

    private static ChatMessage User(string content, Guid id) => new(ChatRole.User, content, Id: id);
    private static ChatMessage Assistant(string content) => new(ChatRole.Assistant, content);

    private static List<AgentMessage> FullHistory(Guid firstUserId) => new()
    {
        new(AgentMessageRole.User, "first"),
        new(
            AgentMessageRole.Assistant,
            "tool step text",
            ToolCalls: new[] { new AgentToolCall("call-1", "read_text_file", "{}") }),
        new(AgentMessageRole.Tool, "file content", Name: "read_text_file", ToolCallId: "call-1"),
        new(AgentMessageRole.Assistant, "first answer"),
        new(AgentMessageRole.User, "second"),
        new(AgentMessageRole.Assistant, "second answer")
    };

    [Fact]
    public void CreateJson_KeepsOnlyToolSteps()
    {
        Guid firstUserId = Guid.NewGuid();
        ChatMessage[] chat =
        {
            User("first", firstUserId),
            Assistant("first answer"),
            User("second", Guid.NewGuid()),
            Assistant("second answer")
        };

        string json = AgentHistoryDocument.CreateJson(FullHistory(firstUserId), chat);
        AgentHistoryDocument? document = JsonSerializer.Deserialize<AgentHistoryDocument>(json, Options);

        Assert.NotNull(document);
        Assert.Equal(AgentHistoryDocument.CurrentVersion, document.Version);
        AgentHistoryFragment fragment = Assert.Single(document.Fragments);
        Assert.Equal(firstUserId, fragment.UserMessageId);
        Assert.Equal(2, fragment.Messages.Count);
        Assert.Equal(AgentMessageRole.Tool, fragment.Messages[1].Role);

        Assert.DoesNotContain("first answer", json);
        Assert.DoesNotContain("second answer", json);
    }

    [Fact]
    public void Restore_RebuildsFullSequenceFromChatAndToolSteps()
    {
        Guid firstUserId = Guid.NewGuid();
        ChatMessage[] chat =
        {
            User("first", firstUserId),
            Assistant("first answer"),
            User("second", Guid.NewGuid()),
            Assistant("second answer")
        };

        string json = AgentHistoryDocument.CreateJson(FullHistory(firstUserId), chat);
        AgentHistoryDocument? document = JsonSerializer.Deserialize<AgentHistoryDocument>(json, Options);
        Assert.NotNull(document);
        Assert.Single(document.Fragments);
        Assert.Equal(2, document.Fragments[0].Messages.Count);

        List<AgentMessage> restored = AgentHistoryDocument.Restore(chat, json);

        Assert.Equal(6, restored.Count);
        Assert.Equal("first", restored[0].Content);
        Assert.Equal(AgentMessageRole.Assistant, restored[1].Role);
        Assert.Single(restored[1].ToolCalls!);
        Assert.Equal("call-1", restored[2].ToolCallId);
        Assert.Equal("first answer", restored[3].Content);
        Assert.Equal("second", restored[4].Content);
        Assert.Equal("second answer", restored[5].Content);
        Assert.Equal(1, restored.Count(message => message.Content == "first answer"));
    }

    [Fact]
    public void Restore_ReadsLegacyListFormat()
    {
        Guid firstUserId = Guid.NewGuid();
        ChatMessage[] chat =
        {
            User("first", firstUserId),
            Assistant("first answer")
        };
        string legacy = JsonSerializer.Serialize(FullHistory(firstUserId).Take(4).ToArray(), Options);

        List<AgentMessage> restored = AgentHistoryDocument.Restore(chat, legacy);

        Assert.Equal(4, restored.Count);
        Assert.Equal("first answer", restored[3].Content);
    }

    [Fact]
    public void Restore_WithoutJson_BuildsHistoryFromChat()
    {
        ChatMessage[] chat =
        {
            new(ChatRole.System, "system"),
            User("first", Guid.NewGuid()),
            Assistant("first answer")
        };

        List<AgentMessage> restored = AgentHistoryDocument.Restore(chat, null);

        Assert.Equal(2, restored.Count);
        Assert.Equal(AgentMessageRole.User, restored[0].Role);
        Assert.Equal("first answer", restored[1].Content);
    }

    [Fact]
    public void FailedToolStep_KeepsStatusAfterRestore()
    {
        Guid userId = Guid.NewGuid();
        ChatMessage[] chat = { User("first", userId), Assistant("first answer") };
        var history = new List<AgentMessage>
        {
            new(AgentMessageRole.User, "first"),
            new(
                AgentMessageRole.Assistant,
                "step",
                ToolCalls: new[] { new AgentToolCall("call-1", "read_text_file", "{}") }),
            new(
                AgentMessageRole.Tool,
                "file was not found",
                Name: "read_text_file",
                ToolCallId: "call-1",
                IsSuccess: false),
            new(AgentMessageRole.Assistant, "first answer")
        };

        string json = AgentHistoryDocument.CreateJson(history, chat);
        List<AgentMessage> restored = AgentHistoryDocument.Restore(chat, json);

        AgentMessage tool = Assert.Single(
            restored,
            message => message.Role == AgentMessageRole.Tool);
        Assert.False(tool.IsSuccess);

        ChatMessage display = tool.ToChatMessage();
        Assert.Equal(ChatContentKind.ToolResult, display.Kind);
        Assert.True(display.ToolFailed);
    }

    [Fact]
    public void CollectFragments_PlacesStepsAfterTheirUserMessages()
    {
        Guid firstUserId = Guid.NewGuid();
        Guid secondUserId = Guid.NewGuid();
        ChatMessage[] chat =
        {
            User("first", firstUserId),
            Assistant("first answer"),
            User("second", secondUserId),
            Assistant("second answer")
        };
        var history = new List<AgentMessage>(FullHistory(firstUserId));
        history.Add(new AgentMessage(AgentMessageRole.User, "second"));
        history.Add(new AgentMessage(AgentMessageRole.Assistant, "second answer"));

        List<AgentHistoryFragment> fragments = AgentHistoryDocument.CollectFragments(history, chat);

        Assert.Single(fragments);
        Assert.Equal(firstUserId, fragments[0].UserMessageId);
        Assert.Equal(2, fragments[0].Messages.Count);
    }

    [Fact]
    public void CreateJson_SkipsSystemPromptAndDroppedTurns()
    {
        Guid firstUserId = Guid.NewGuid();
        ChatMessage[] chat = { User("first", firstUserId), Assistant("first answer") };
        var history = new List<AgentMessage>(FullHistory(firstUserId));
        history.Insert(0, SystemPrompt);

        string json = AgentHistoryDocument.CreateJson(history, chat);
        AgentHistoryDocument? document = JsonSerializer.Deserialize<AgentHistoryDocument>(json, Options);

        Assert.NotNull(document);
        Assert.Single(document.Fragments);
        Assert.Equal(firstUserId, document.Fragments[0].UserMessageId);
    }
}
