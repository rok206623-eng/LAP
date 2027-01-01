
using LAP.Core.Chat;

namespace LAP.Context.Tokenization;

public interface IContextTokenCounter
{
    Task<int> CountTokensAsync(
        IReadOnlyList<ChatMessage> messages,
        CancellationToken cancellationToken = default);
}
