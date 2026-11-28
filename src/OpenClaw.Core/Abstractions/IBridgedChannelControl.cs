using OpenClaw.Core.Models;

namespace OpenClaw.Core.Abstractions;

public interface IBridgedChannelControl : IChannelAdapter
{
    string? SelfId { get; }
    IReadOnlyList<string> SelfIds { get; }
    ValueTask SendTypingAsync(string recipientId, bool isTyping, string? accountId, CancellationToken ct);

    /// <summary>Updates a typing indicator, optionally scoped to an inbound message.</summary>
    /// <param name="recipientId">Channel recipient or conversation.</param>
    /// <param name="isTyping">Whether to start or stop the indicator.</param>
    /// <param name="accountId">Channel account, if available.</param>
    /// <param name="messageId">
    /// Inbound provider message id when available (e.g. Feishu Typing reaction).
    /// WhatsApp-style session typing may ignore it.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    ValueTask SendTypingAsync(
        string recipientId,
        bool isTyping,
        string? accountId,
        string? messageId,
        CancellationToken ct)
        => SendTypingAsync(recipientId, isTyping, accountId, ct);

    ValueTask SendReadReceiptAsync(string messageId, string? remoteJid, string? participant, string? accountId, CancellationToken ct);
}
