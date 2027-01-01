using System.Text;
using LAP.Core.Chat;

namespace LAP.Context.Tokenization;

/// <summary>Approximate Unicode-text token estimate; not a model tokenizer.</summary>
public sealed class ApproximateTokenCounter : IContextTokenCounter
{
    private const int MessageOverhead = 4;

    public Task<int> CountTokensAsync(IReadOnlyList<ChatMessage> messages, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);
        cancellationToken.ThrowIfCancellationRequested();
        long total = 0;
        foreach (ChatMessage message in messages)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ArgumentNullException.ThrowIfNull(message);
            total += MessageOverhead + EstimateText(message.Content);
            if (total >= int.MaxValue)
                return Task.FromResult(int.MaxValue);
        }
        return Task.FromResult((int)total);
    }

    private static int EstimateText(string text)
    {
        long total = 0;
        int runes = 0;
        int divisor = 4;
        foreach (Rune rune in text.EnumerateRunes())
        {
            if (Rune.IsWhiteSpace(rune))
            {
                total += CountRun(runes, divisor);
                runes = 0;
                divisor = 4;
                continue;
            }
            runes++;
            if (IsCyrillic(rune))
                divisor = Math.Min(divisor, 2);
            else if (!Rune.IsLetterOrDigit(rune))
                divisor = Math.Min(divisor, 3);
        }
        total += CountRun(runes, divisor);
        return total >= int.MaxValue ? int.MaxValue : (int)total;
    }

    private static int CountRun(int length, int divisor) =>
        length == 0 ? 0 : (length + divisor - 1) / divisor;

    private static bool IsCyrillic(Rune rune) =>
        rune.Value is >= 0x0400 and <= 0x052F or >= 0x2DE0 and <= 0x2DFF or >= 0xA640 and <= 0xA69F;
}
