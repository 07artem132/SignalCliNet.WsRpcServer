using SignalCli.Models.Signal.Message;
using WsRpcServer.Services;

namespace SignalCliNet.WsRpcServer.Interfaces;

public interface ISignalMessageRpc : IRpcService
{
    /// <summary>
    /// Sends a text message from <paramref name="account"/> to <paramref name="recipients"/>.
    /// </summary>
    /// <param name="account">The sending account.</param>
    /// <param name="recipients">The recipients (user identifiers and/or authorized group ids).</param>
    /// <param name="message">The message body.</param>
    /// <param name="messageId">
    /// Optional client-generated idempotency key (add-ops-observability, task 3.3). When supplied, the
    /// send is deduplicated durably at the chokepoint (a retry with the same key returns the original
    /// result without re-sending or double-charging the budget). When omitted, behaviour is unchanged.
    /// Consumed by the chokepoint, not by signal-cli.
    /// </param>
    /// <param name="textStyle">
    /// Optional explicit <c>start:length:STYLE</c> ranges, indexed in UTF-16 units of the literal
    /// message. No markup parsing. Use the named RPC argument <c>textStyle</c>.
    /// </param>
    /// <param name="cancellationToken">A cancellation token.</param>
    Task<SendMessageResponse> SendTextMessage(
        string account,
        IEnumerable<string> recipients,
        string message,
        string? messageId = null,
        string[]? textStyle = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Sends one message with images from <paramref name="account"/> to one group or to one or more users.
    /// Never queued or merged with other messages. Refused before hand-off with <c>-32602</c> and
    /// <c>data {"reason", "handoff": false}</c>; any other error means the delivery outcome is unknown.
    /// </summary>
    /// <param name="account">The sending account.</param>
    /// <param name="recipients">Exactly one group, or one or more users.</param>
    /// <param name="message">The message body; may be empty.</param>
    /// <param name="messageId">Optional idempotency key, as in <see cref="SendTextMessage"/>.</param>
    /// <param name="textStyle">Optional style ranges, as in <see cref="SendTextMessage"/>.</param>
    /// <param name="images">
    /// Required: one or two PNG or JPEG files in canonical base64, at most 1 MiB decoded each.
    /// Paths, URLs and data URIs are refused.
    /// </param>
    /// <param name="cancellationToken">A cancellation token.</param>
    Task<SendMessageResponse> SendImageMessage(
        string account,
        IEnumerable<string> recipients,
        string message,
        string? messageId = null,
        string[]? textStyle = null,
        string[]? images = null,
        CancellationToken cancellationToken = default);
}
