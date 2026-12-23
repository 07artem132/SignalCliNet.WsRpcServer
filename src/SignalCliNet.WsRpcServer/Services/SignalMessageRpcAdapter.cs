using Microsoft.Extensions.Logging;
using SignalCli.Interfaces.Rpc;
using SignalCli.Interfaces.Signal;
using SignalCli.Models.Signal.Message;
using SignalCliNet.WsRpcServer.Interfaces;
using SignalCliNet.WsRpcServer.Security;
using SignalCliNet.WsRpcServer.Security.Fail;
using SignalCliNet.WsRpcServer.Serialization;
using StreamJsonRpc.Protocol;
using WsRpcServer.Exceptions;

namespace SignalCliNet.WsRpcServer.Services;

public class SignalMessageRpcAdapter(
    ISignalMessage signalMessage,
    IJsonRpcClientProvider rpcClientProvider,
    UpstreamSendFailureMapper failureMapper,
    ILogger<SignalMessageRpcAdapter> logger)
    : ISignalMessageRpc
{
    private readonly ISignalMessage _signalMessage =
        signalMessage ?? throw new ArgumentNullException(nameof(signalMessage));

    private readonly IJsonRpcClientProvider _rpcClientProvider =
        rpcClientProvider ?? throw new ArgumentNullException(nameof(rpcClientProvider));

    private readonly UpstreamSendFailureMapper _failureMapper =
        failureMapper ?? throw new ArgumentNullException(nameof(failureMapper));

    private readonly ILogger<SignalMessageRpcAdapter> _logger =
        logger ?? throw new ArgumentNullException(nameof(logger));

    public async Task<SendMessageResponse> SendTextMessage(
        string account,
        IEnumerable<string> recipients,
        string message,
        string? messageId = null,
        string[]? textStyle = null,
        CancellationToken cancellationToken = default)
    {
        // privacy (CLAUDE rule #4): не логувати account(=E.164)/messageId — лише факт виклику.
        // messageId (idempotency-key) обробляє chokepoint (dedup); тут — не для signal-cli, ігноруємо.
        _logger.LogInformation("RPC: Request to send text message");

        var recipientList = ResolveRecipients(account, recipients);

        try
        {
            var builder = new TextMessageOptions.Builder(account, recipientList, message ?? string.Empty);
            if (textStyle is { Length: > 0 })
                builder.WithTextStyles(textStyle);

            return await _signalMessage.SendTextMessageAsync(builder.Build(), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // V10 catch-матриця (tasks 2.1/2.2/2.3): типізовані upstream (-4/-5/-6/base JSON-RPC) + non-RPC
            // (cancel/IO/timeout/disposed) → санітизовані коди; -5/-6 тригерять global-pause; restart-cancel
            // (W10) відрізняється від client-cancel. Мапер повертає виняток для (пере)кидання.
            var mapped = _failureMapper.Map(ex, cancellationToken, "sendTextMessage");
            if (ReferenceEquals(mapped, ex))
                throw;   // пропускаємо оригінал (client-cancel / уже-санітизований) зі збереженням стеку
            throw mapped;
        }
    }

    /// <inheritdoc />
    public async Task<SendMessageResponse> SendImageMessage(
        string account,
        IEnumerable<string> recipients,
        string message,
        string? messageId = null,
        string[]? textStyle = null,
        string[]? images = null,
        CancellationToken cancellationToken = default)
    {
        // Вміст, межі й склад отримувачів уже перевірив chokepoint (ImagePreflight).
        ArgumentNullException.ThrowIfNull(images);
        _logger.LogInformation("RPC: запит на надсилання повідомлення із зображеннями");

        var recipientList = ResolveRecipients(account, recipients);
        var groups = recipientList.Where(static r => r.IsGroup).Select(static r => r.Identifier).ToArray();

        // SendAttachmentAsync фасаду не приймає готових діапазонів стилів, тому складаємо той самий `send` тут.
        var parameters = new SendMessageFullParameters(
            Account: account,
            Recipients: recipientList.Where(static r => !r.IsGroup).Select(static r => r.Identifier).ToArray(),
            GroupIds: groups.Length == 0 ? null : groups,
            NoteToSelf: false,
            EndSession: false,
            Message: message ?? string.Empty,
            Attachments: images.Select(ImagePreflight.ToDataUri).ToArray(),
            Mentions: null,
            TextStyle: textStyle is { Length: > 0 } ? textStyle : null,
            QuoteTimestamp: null,
            QuoteAuthor: null,
            QuoteMessage: null,
            QuoteMention: null,
            QuoteTextStyle: null,
            QuoteAttachment: null,
            PreviewUrl: null,
            PreviewTitle: null,
            PreviewDescription: null,
            PreviewImage: null,
            Sticker: null,
            StoryTimestamp: null,
            StoryAuthor: null,
            EditTimestamp: null);

        try
        {
            // Повз ISignalCliClient: він пише повний виняток у лог, а signal-cli вкладає в текст помилки
            // завантаження весь data URI.
            return await _rpcClientProvider.Client.InvokeMethodAsync(
                "send",
                parameters,
                SignalCliSerializerContext.Default.SendMessageFullParameters,
                SignalCliSerializerContext.Default.SendMessageResponse,
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            var mapped = _failureMapper.MapImageSend(ex, cancellationToken);
            if (ReferenceEquals(mapped, ex))
                throw;
            throw mapped;
        }
    }

    // Розпізнаємо групу-recipient (base64 group-id, НЕ валідний user-recipient) → GroupRecipient;
    // решта — UserRecipient. Без GroupClaim chokepoint відсіює group-id ще до адаптера (лишається
    // user-only поведінка); з GroupClaim gate вже авторизував групу — тут лише коректний recipient-тип.
    private static List<IRecipient> ResolveRecipients(string account, IEnumerable<string> recipients)
    {
        if (string.IsNullOrWhiteSpace(account))
            throw new RpcErrorException(JsonRpcErrorCode.InvalidParams, "Account cannot be empty");

        var recipientList = recipients?
            .Where(static r => !string.IsNullOrWhiteSpace(r))
            .Select(static r => ToRecipient(r))
            .DistinctBy(static r => (r.IsGroup, r.Identifier))
            .ToList() ?? [];

        return recipientList.Count > 0
            ? recipientList
            : throw new RpcErrorException(JsonRpcErrorCode.InvalidParams, "At least one recipient is required");
    }

    // Класифікація recipient'а: група (base64 group-id, не валідний user-id) → GroupRecipient; інакше
    // UserRecipient. «Не user-id» відсікає довгий E.164/username, який теоретично матчить group-регекс.
    private static IRecipient ToRecipient(string raw)
    {
        // add-team-notify: alias-адресат мапиться ЛИШЕ через уже авторизований chokepoint'ом резолв
        // (SignalCallContext). Нерезолвлений alias → -32602, ніколи не йде в signal-cli як «user».
        if (TeamAlias.IsAliasRecipient(raw))
        {
            return SignalCallContext.ResolvedAliases is { } map && map.TryGetValue(raw.Trim(), out var groupId)
                ? new GroupRecipient(groupId)
                : throw new RpcErrorException(JsonRpcErrorCode.InvalidParams, "Recipient alias is not resolved.");
        }

        return RecipientValidator.IsValidGroupId(raw) &&
        !RecipientValidator.TryNormalizeUserRecipient(raw, out _, out _)
            ? new GroupRecipient(raw.Trim())
            : new UserRecipient(raw);
    }
}
