using LAP.Context.Tokenization;
using LAP.Core.Chat;

namespace LAP.Context.Tests;

[TestClass]
public class ApproximateTokenCounterTests
{
    [TestMethod]
    public async Task CountTokensAsync_EmptyHistory_ReturnsZero()
    {
        Assert.AreEqual(0, await new ApproximateTokenCounter().CountTokensAsync(Array.Empty<ChatMessage>()));
    }

    [TestMethod]
    public async Task CountTokensAsync_IncludesMessageOverheadAndSupportsRussianAndEnglish()
    {
        var counter = new ApproximateTokenCounter();
        int result = await counter.CountTokensAsync(
        [
            new ChatMessage(ChatRole.User, "hello world"),
            new ChatMessage(ChatRole.Assistant, "Привет, мир")
        ]);

        Assert.IsTrue(result > 8);
        Assert.IsTrue(result < 40);
    }

    [TestMethod]
    public async Task CountTokensAsync_LongTextProducesLargerEstimate()
    {
        var counter = new ApproximateTokenCounter();
        int shortText = await counter.CountTokensAsync([new ChatMessage(ChatRole.User, "Hi")]);
        int longText = await counter.CountTokensAsync(
            [new ChatMessage(ChatRole.User, string.Concat(Enumerable.Repeat("слово", 100)))]);

        Assert.IsTrue(longText > shortText);
    }

    [TestMethod]
    public async Task CountTokensAsync_ObservesCancellation()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            new ApproximateTokenCounter().CountTokensAsync(
                [new ChatMessage(ChatRole.User, "text")], cancellation.Token));
    }
}
