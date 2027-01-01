
using LAP.Context.Budget;
using LAP.Context.Management;
using LAP.Context.Preparation;
using LAP.Core.Chat;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace LAP.Context.Tests;

[TestClass]
public class ContextManagerTests
{
    private static ChatMessage User(string content) =>
        new(ChatRole.User, content);

    private static ChatMessage Assistant(string content) =>
        new(ChatRole.Assistant, content);

    private static ChatMessage System(string content) =>
        new(ChatRole.System, content);

    private static ContextBudget Budget(int availableTokens) =>
        new(
            contextWindowTokens: availableTokens,
            reservedOutputTokens: 0);

    [TestMethod]
    public async Task PrepareAsync_WhenHistoryFits_KeepsEverything()
    {
        var messages = new[]
        {
            User("Hello"),
            Assistant("Hi")
        };

        var counter = new FakeTokenCounter(
            history => history.Sum(message => message.Content.Length));

        var manager = new ContextManager(counter);

        ContextPreparationResult result = await manager.PrepareAsync(
            messages,
            Budget(100));

        Assert.IsTrue(result.IsSuccessful);
        Assert.AreEqual(2, result.Messages.Count);
        Assert.AreEqual(0, result.DroppedMessageCount);
        Assert.AreEqual(7, result.PromptTokens);
        Assert.AreEqual(1, result.TokenCountCalls);
        Assert.AreEqual(1, counter.Calls);
    }

    [TestMethod]
    public async Task PrepareAsync_WhenHistoryOverflows_RemovesOldTurns()
    {
        var messages = new[]
        {
            User("111"),
            Assistant("111"),
            User("222"),
            Assistant("222"),
            User("333"),
            Assistant("333")
        };

        var counter = new FakeTokenCounter(
            history => history.Sum(message => message.Content.Length));

        var manager = new ContextManager(counter);

        ContextPreparationResult result = await manager.PrepareAsync(
            messages,
            Budget(12));

        Assert.IsTrue(result.IsSuccessful);

        Assert.AreEqual(4, result.Messages.Count);
        Assert.AreEqual("222", result.Messages[0].Content);
        Assert.AreEqual("222", result.Messages[1].Content);
        Assert.AreEqual("333", result.Messages[2].Content);
        Assert.AreEqual("333", result.Messages[3].Content);

        Assert.AreEqual(2, result.DroppedMessageCount);
        Assert.AreEqual(12, result.PromptTokens);
        Assert.AreEqual(3, result.TokenCountCalls);
    }

    [TestMethod]
    public async Task PrepareAsync_WhenHistoryOverflows_PreservesSystemMessages()
    {
        var messages = new[]
        {
            System("S"),
            User("111"),
            Assistant("111"),
            System("T"),
            User("222"),
            Assistant("222"),
            User("333"),
            Assistant("333")
        };

        var counter = new FakeTokenCounter(
            history => history.Sum(message => message.Content.Length));

        var manager = new ContextManager(counter);

        ContextPreparationResult result = await manager.PrepareAsync(
            messages,
            Budget(8));

        Assert.IsTrue(result.IsSuccessful);

        Assert.AreEqual(4, result.Messages.Count);

        Assert.AreEqual(ChatRole.System, result.Messages[0].Role);
        Assert.AreEqual("S", result.Messages[0].Content);

        Assert.AreEqual(ChatRole.System, result.Messages[1].Role);
        Assert.AreEqual("T", result.Messages[1].Content);

        Assert.AreEqual("333", result.Messages[2].Content);
        Assert.AreEqual("333", result.Messages[3].Content);

        Assert.AreEqual(4, result.DroppedMessageCount);
        Assert.AreEqual(8, result.PromptTokens);
    }

    [TestMethod]
    public async Task PrepareAsync_WhenMandatoryHistoryOverflows_ReturnsFailure()
    {
        var messages = new[]
        {
            User("111"),
            Assistant("111"),
            User("222"),
            Assistant("222")
        };

        var counter = new FakeTokenCounter(
            history => history.Sum(message => message.Content.Length));

        var manager = new ContextManager(counter);

        ContextPreparationResult result = await manager.PrepareAsync(
            messages,
            Budget(5));

        Assert.IsFalse(result.IsSuccessful);

        Assert.AreEqual(2, result.Messages.Count);
        Assert.AreEqual(6, result.PromptTokens);
        Assert.AreEqual(2, result.DroppedMessageCount);
        Assert.AreEqual(2, result.TokenCountCalls);
        Assert.IsNotNull(result.Error);
    }

    [TestMethod]
    public async Task PrepareAsync_WhenHistoryIsEmpty_ReturnsEmptySuccess()
    {
        var messages = Array.Empty<ChatMessage>();

        var counter = new FakeTokenCounter(
            history => history.Count);

        var manager = new ContextManager(counter);

        ContextPreparationResult result = await manager.PrepareAsync(
            messages,
            Budget(100));

        Assert.IsTrue(result.IsSuccessful);
        Assert.AreEqual(0, result.Messages.Count);
        Assert.AreEqual(0, result.PromptTokens);
        Assert.AreEqual(0, result.DroppedMessageCount);
        Assert.AreEqual(0, result.TokenCountCalls);
        Assert.AreEqual(0, counter.Calls);
    }

    [TestMethod]
    public async Task PrepareAsync_NeverExceedsFiveTokenCountCalls()
    {
        var messages = new List<ChatMessage>();

        for (int i = 0; i < 11; i++)
        {
            messages.Add(User("x"));
            messages.Add(Assistant("x"));
        }

        var counter = new FakeTokenCounter(
            history => history.Count);

        var manager = new ContextManager(counter);

        ContextPreparationResult result = await manager.PrepareAsync(
            messages,
            Budget(10));

        Assert.IsTrue(result.IsSuccessful);
        Assert.IsTrue(result.TokenCountCalls <= 5);
        Assert.AreEqual(result.TokenCountCalls, counter.Calls);
    }
}
