
using LAP.Context.Tokenization;
using LAP.Core.Chat;

namespace LAP.Context.Tests;

internal sealed class FakeTokenCounter : IContextTokenCounter
{
    private readonly Func<IReadOnlyList<ChatMessage>, int> _countTokens;

    public int Calls { get; private set; }

    public List<IReadOnlyList<ChatMessage>> CountedMessages { get; } = new();

    public FakeTokenCounter(
        Func<IReadOnlyList<ChatMessage>, int> countTokens)
    {
        _countTokens = countTokens
            ?? throw new ArgumentNullException(nameof(countTokens));
    }

    public Task<int> CountTokensAsync(
        IReadOnlyList<ChatMessage> messages,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        Calls++;

        CountedMessages.Add(messages.ToArray());

        int result = _countTokens(messages);

        return Task.FromResult(result);
    }
}
