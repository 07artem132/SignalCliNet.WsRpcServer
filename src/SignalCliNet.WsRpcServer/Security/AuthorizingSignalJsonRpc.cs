using System.Text.Json;
using Microsoft.Extensions.Logging;
using SignalCli.Models.Signal.Message;
using SignalCliNet.WsRpcServer.Diagnostics;
using SignalCliNet.WsRpcServer.Security.Admission;
using SignalCliNet.WsRpcServer.Security.Fail;
using SignalCliNet.WsRpcServer.Security.Idempotency;
using SignalCliNet.WsRpcServer.Serialization;
using SignalCliNet.WsRpcServer.Services;
using StreamJsonRpc;
using StreamJsonRpc.Protocol;
using WsRpcServer.Exceptions;

namespace SignalCliNet.WsRpcServer.Security;

/// <summary>
/// The single pre-dispatch authorization chokepoint. A <see cref="JsonRpc"/> subclass that, on the
/// reflection dispatch path, forces every RPC call through the declarative policy registry BEFORE the
/// target method runs.
/// </summary>
/// <remarks>
/// Hermetic default-deny (звірка №4): unlike the framework's additive <c>[RpcAuthorize]</c> (open unless
/// attributed), a method with no row in <see cref="IRpcPolicyRegistry"/> is refused with <c>-32601</c>
/// here, before dispatch. The session constructs
/// <c>new AuthorizingSignalJsonRpc(handler, principal, policies, logger)</c> instead of <c>new JsonRpc(handler)</c> (V9).
///
/// Per-connection isolation: each session owns one instance carrying that session's
/// <see cref="SignalPrincipal"/>, so the principal is read fresh per invocation and never held by the
/// shared adapters (V8). The principal is also published to <see cref="SignalCallContext"/> for the
/// duration of each dispatch.
/// </remarks>
public sealed class AuthorizingSignalJsonRpc : JsonRpc
{
    /// <summary>Generous upper bound on a message body (chars) checked before dispatch (D11).</summary>
    private const int MaxMessageTextChars = 64_000;

    private readonly SignalPrincipal _principal;
    private readonly IRpcPolicyRegistry _policies;
    private readonly ILogger? _logger;
    private readonly Func<bool>? _isCredentialLive;
    private readonly Func<IReadOnlyList<string>, AdmissionDecision>? _admitSends;
    private readonly Func<string?, IReadOnlyList<string>, string?, IdempotentSendOutcome>? _beginSend;
    private readonly Action<string, string, string?>? _completeSend;
    private readonly SignalCliGate? _signalCliGate;
    private readonly int _maxInFlight;
    private readonly GroupSendGate? _groupSendGate;
    private readonly ChatCoalescer? _chatCoalescer;

    // Per-connection лічильник in-flight RPC (D12). Interlocked inc на вході dispatch / dec у finally.
    private int _inFlight;

    /// <summary>
    /// Creates the authorizing JSON-RPC chokepoint.
    /// </summary>
    /// <param name="messageHandler">The transport message handler.</param>
    /// <param name="principal">The session principal (Phase-1 loopback = full access).</param>
    /// <param name="policies">The declarative policy registry.</param>
    /// <param name="logger">Optional logger for denials (server-side only).</param>
    /// <param name="isCredentialLive">
    /// Optional per-dispatch credential liveness check (D9/task 1.5). When supplied, it is invoked before
    /// policy evaluation on EVERY dispatch; a <c>false</c> result is refused exactly like default-deny
    /// (sanitized <c>-32601</c>) — so a revoked/expired token session stops dispatching mid-connection.
    /// <c>null</c> (loopback sessions) preserves the unchanged behaviour.
    /// </param>
    /// <param name="admitSends">
    /// Optional send-admission closure (W16, task 3.2/4.1). When supplied, it is invoked ONLY for
    /// send-like methods (those whose policy declares a <c>recipients</c> argument), AFTER the authz
    /// policy and inbound guards but BEFORE dispatch; a denied decision short-circuits to <c>-32005</c>
    /// with an in-band <c>retry_after</c>. <c>null</c> (admission disabled) skips admission entirely.
    /// </param>
    /// <param name="signalCliGate">
    /// Optional server-wide non-blocking concurrency gate (G6, task 3.3) acquired around dispatch of
    /// non-<see cref="RpcPolicyKind.Public"/> methods. When full, the call is refused with <c>-32005</c>
    /// (<c>retry_after=1</c>). <c>null</c> (admission disabled) leaves dispatch ungated.
    /// </param>
    /// <param name="maxInFlightPerConnection">
    /// Per-connection in-flight dispatch cap (D12, task 3.3) for non-<see cref="RpcPolicyKind.Public"/>
    /// methods. <c>0</c> (admission disabled) means no cap. Exceeding it refuses immediately with
    /// <c>-32005</c> (<c>retry_after=1</c>) — no queue.
    /// </param>
    /// <param name="groupSendGate">
    /// Optional group-claim send-gate (add-group-claim-receive, task 2.3/2.5). When supplied AND enabled, a
    /// send whose recipient is a GROUP through a shared-bot account is authorized by a valid
    /// <c>(identity, group)</c> binding + anchor-membership — NOT account ownership — before dispatch; a
    /// denied group is refused with <c>-32007</c>. <c>null</c> (feature disabled) leaves the send path
    /// unchanged (user-recipient validation + account-guard exactly as before).
    /// </param>
    /// <param name="beginSend">
    /// Optional idempotent send coordinator (W16 + T6 dedup, task 3.3). When supplied it SUPERSEDES
    /// <paramref name="admitSends"/> for send-like methods: it runs the durable dedup-lookup BEFORE
    /// admission and, on a miss, admission + an atomic <c>pending</c> claim. A dedup <c>done</c> hit
    /// returns the saved result; a <c>pending</c> hit → <c>-32011</c> (outcome unknown); a denial →
    /// <c>-32005</c>. <c>null</c> falls back to <paramref name="admitSends"/> (or no admission).
    /// </param>
    /// <param name="completeSend">
    /// Optional completion hook (task 3.3) invoked after a successful keyed send with
    /// <c>(messageId, resultJson, dedupScope)</c> to mark the dedup row <c>done</c>. Paired with
    /// <paramref name="beginSend"/>; <c>dedupScope</c> is <c>chat:&lt;groupId&gt;</c> for a send to exactly one
    /// gated group (add-team-notify), otherwise <c>null</c> (per-identity).
    /// </param>
    /// <param name="chatCoalescer">
    /// Optional per-chat coalescer (add-team-notify): a gated send to exactly one group that is not the first
    /// in the chat's window is queued instead of dispatched. Ignored when disabled.
    /// </param>
    public AuthorizingSignalJsonRpc(
        IJsonRpcMessageHandler messageHandler,
        SignalPrincipal principal,
        IRpcPolicyRegistry policies,
        ILogger? logger = null,
        Func<bool>? isCredentialLive = null,
        Func<IReadOnlyList<string>, AdmissionDecision>? admitSends = null,
        SignalCliGate? signalCliGate = null,
        int maxInFlightPerConnection = 0,
        GroupSendGate? groupSendGate = null,
        Func<string?, IReadOnlyList<string>, string?, IdempotentSendOutcome>? beginSend = null,
        Action<string, string, string?>? completeSend = null,
        ChatCoalescer? chatCoalescer = null)
        : base(messageHandler)
    {
        _principal = principal ?? throw new ArgumentNullException(nameof(principal));
        _policies = policies ?? throw new ArgumentNullException(nameof(policies));
        _logger = logger;
        _isCredentialLive = isCredentialLive;
        _admitSends = admitSends;
        _beginSend = beginSend;
        _completeSend = completeSend;
        _signalCliGate = signalCliGate;
        _maxInFlight = maxInFlightPerConnection;
        _groupSendGate = groupSendGate is { Enabled: true } ? groupSendGate : null;
        _chatCoalescer = chatCoalescer is { Enabled: true } ? chatCoalescer : null;
    }

    /// <inheritdoc />
    protected override async ValueTask<JsonRpcMessage> DispatchRequestAsync(
        JsonRpcRequest request,
        TargetMethod targetMethod,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(targetMethod);

        var method = request.Method ?? string.Empty;

        // 0. Re-чек живучості креденшелу (D9/1.5): ДО політики, на кожен dispatch. Мертвий токен
        //    (revoked/expired) → та сама відмова, що й default-deny (sanitized -32601) + warning.
        if (_isCredentialLive is not null && !_isCredentialLive())
        {
            _logger?.LogWarning(
                "Chokepoint: креденшел сесії більше не живий (revoked/expired) — відмова dispatch {Method} (-32601)",
                method);
            return Error(request, JsonRpcErrorCode.MethodNotFound, "Method not found.");
        }

        // 1. Герметичний default-deny: метод без явної політики → -32601 ще до виконання тіла.
        var policy = _policies.Resolve(method);
        if (policy is null)
        {
            // privacy: логуємо лише ім'я методу (не PII); клієнту — generic -32601.
            _logger?.LogWarning("Chokepoint: RPC-метод {Method} не має явної політики — відмова (-32601)", method);
            return Error(request, JsonRpcErrorCode.MethodNotFound, "Method not found.");
        }

        // 1b. Admin-гейт (task 3.1): admin-метод для не-admin principal → -32001 (санітизовано, як
        //     default-deny). Admin-канал — окремий mTLS-порт; на плейн-порту жоден principal не IsAdmin,
        //     тож admin-методи там завжди відмовляють. Санітизований generic -32001 не розкриває існування.
        if (policy.Kind == RpcPolicyKind.Admin && !_principal.IsAdmin)
        {
            _logger?.LogWarning("Chokepoint: admin-метод {Method} для не-admin principal — відмова (-32001)", method);
            return Error(request, (JsonRpcErrorCode)AccountIsolationGuard.UnauthorizedErrorCode, "Access denied.");
        }

        // 1c. sendImageMessage: зображення, адресати й стилі — ДО решти guard-ів, admission та idempotency claim,
        //     тож відмова має маркер handoff:false і не лишає слідів. Порожній виклик слугує пробою підтримки.
        var isImageSend = policy.Method == ImagePreflight.Method;
        if (isImageSend && CheckImageSend(policy, request) is { } imageError)
            return imageError;

        // 2. Inbound guards (pre-dispatch): anti-IDOR по account + валідація recipient/тексту (D11).
        //    Відмови кидають RpcErrorException; конвертуємо у детермінований JsonRpcError.
        //    Group-claim (add-group-claim-receive): виявляємо gated shared-bot group-send — тоді account-guard
        //    пропускається (авторизація = group binding), а group-recipient'и валідуються gate'ом нижче.
        var groupSend = ResolveGroupSend(policy, request);
        try
        {
            RunInboundGuards(policy, request, groupSend is not null);
        }
        catch (RpcErrorException ex)
        {
            // Санітизація (3.1): generic клієнту, деталі — в лог; той самий шлях, що й для помилок диспетчу.
            return new JsonRpcError
            {
                RequestId = request.RequestId,
                Error = RpcErrorSanitizer.CreateDetail(ex, method, _logger),
            };
        }

        // 2a. Group-claim send-gate (tasks 2.3/2.5): кожна група-таргет через shared-bot має мати активний
        //     binding + anchor ∈ members(G). Deny → -32007 (санітизовано, anti-oracle). Async (member-cache).
        Dictionary<string, string>? resolvedAliases = null;
        string? chatGroupId = null;
        if (groupSend is { } gs)
        {
            // add-team-notify: alias-адресат → група команди виклику. Чужий/неіснуючий alias дає ту саму
            // -32007, що й група без binding (anti-oracle). Лог — без alias і group-id (privacy, task 4.1).
            foreach (var alias in gs.Aliases)
            {
                var (aliasDecision, aliasGroupId) = await _groupSendGate!
                    .EvaluateAliasAsync(_principal.Name, gs.Account, alias, cancellationToken).ConfigureAwait(false);
                if (!aliasDecision.Allowed || aliasGroupId is null)
                {
                    _logger?.LogInformation(
                        "Chokepoint: alias-send {Method} відхилено send-gate'ом ({Reason}) → -32007",
                        method, aliasDecision.Reason);
                    return Error(
                        request, (JsonRpcErrorCode)GroupClaimErrorCodes.SendDenied, GroupClaimErrorCodes.SendDeniedMessage);
                }

                (resolvedAliases ??= new Dictionary<string, string>(StringComparer.Ordinal))[TeamAlias.RecipientPrefix + alias] = aliasGroupId;
            }

            foreach (var groupId in gs.Groups)
            {
                var decision = await _groupSendGate!
                    .EvaluateAsync(_principal.Name, gs.Account, groupId, cancellationToken).ConfigureAwait(false);
                if (!decision.Allowed)
                {
                    _logger?.LogInformation(
                        "Chokepoint: group-send {Method} відхилено send-gate'ом ({Reason}) → -32007",
                        method, decision.Reason);
                    return Error(
                        request, (JsonRpcErrorCode)GroupClaimErrorCodes.SendDenied, GroupClaimErrorCodes.SendDeniedMessage);
                }
            }

            // Рівно один чат-адресат (група/alias на ту саму групу) і жодного user-recipient → dedup і
            // coalescing за чатом (add-team-notify): той самий (groupId, messageId) іде один раз незалежно від
            // identity, команди чи alias.
            var targets = gs.Groups.Concat(resolvedAliases?.Values ?? Enumerable.Empty<string>()).Distinct(StringComparer.Ordinal).ToList();
            if (targets.Count == 1 && gs.UserRecipientCount == 0)
                chatGroupId = targets[0];
        }

        // Відмова у стилях має передувати admission, idempotency claim і черзі coalescer.
        if (policy.Method == "sendTextMessage" &&
            TextStylePreflight.Check(request, chatGroupId is not null && _chatCoalescer is not null) is { } styleError)
        {
            return styleError;
        }

        var dedupScope = chatGroupId is null ? null : IdempotentSendCoordinator.ChatScope(chatGroupId);

        // 2b. Admission + idempotency (W16, tasks 3.2/3.3/4.1): ЛИШЕ для send-like методів (політика несе
        //     recipients). Виконується ПІСЛЯ authz-політики й guard-ів (default-deny перший), ДО dispatch.
        //     _beginSend (координатор dedup+admission) СУПЕРСЕДИТЬ _admitSends: dedup-lookup ПЕРЕД admission
        //     (T6). Deny → -32005 (S9). recipients/messageId витягуємо тим самим шляхом, що й guard (D11).
        var isSendLike = policy.RecipientsArgName is not null;
        string? pendingMessageId = null;   // set лише коли claim'нуто pending-рядок (треба Complete після send)
        if (isSendLike && (_beginSend is not null || _admitSends is not null))
        {
            var recipients = ExtractStringList(request, policy.RecipientsArgName!, policy.RecipientsArgIndex);

            if (_beginSend is not null)
            {
                var messageId = policy.MessageIdArgName is null
                    ? null
                    : ExtractString(request, policy.MessageIdArgName, policy.MessageIdArgIndex);

                var outcome = _beginSend(messageId, recipients, dedupScope);
                switch (outcome.Kind)
                {
                    case IdempotentSendKind.DedupDone:
                        // Idempotency hit done → збережений результат БЕЗ admission/декременту (T6/C2).
                        _logger?.LogInformation(
                            "Chokepoint: send {Method} дедупльовано (hit done) → збережений результат.", method);
                        AppDiagnostics.Send(AppDiagnostics.SendResult.Deduped);
                        return DedupSavedResult(request, outcome.SavedResultJson);

                    case IdempotentSendKind.OutcomeUnknown:
                        // Idempotency hit pending (at-most-once, W13): outcome unknown, БЕЗ авто-повтору.
                        _logger?.LogWarning(
                            "Chokepoint: send {Method} — idempotency pending, outcome unknown → -32011.", method);
                        return Error(
                            request, (JsonRpcErrorCode)FailPathErrorCodes.OutcomeUnknown, FailPathErrorCodes.OutcomeUnknownMessage);

                    case IdempotentSendKind.Denied:
                        var denied = outcome.Decision!;
                        _logger?.LogInformation(
                            "Chokepoint: send {Method} відхилено admission ({Reason}, retry_after={RetryAfter}s) → -32005",
                            method, denied.Reason, denied.RetryAfterSeconds);
                        AppDiagnostics.Send(denied.Reason == AdmissionDenyReason.GlobalPause
                            ? AppDiagnostics.SendResult.Paused
                            : AppDiagnostics.SendResult.Denied);
                        return RateLimitedError(request, denied.RetryAfterSeconds);

                    case IdempotentSendKind.AdmittedPending:
                        pendingMessageId = messageId;   // claim'нуто → Complete після успішного dispatch
                        break;

                    case IdempotentSendKind.AdmittedFresh:
                    default:
                        break;   // допущено без dedup (messageId відсутній) — далі як зазвичай
                }
            }
            else
            {
                // Legacy-шлях (без координатора): чиста admission-функція (зворотна сумісність/юніт-тести).
                var decision = _admitSends!(recipients);
                if (!decision.Admitted)
                {
                    _logger?.LogInformation(
                        "Chokepoint: send {Method} відхилено admission ({Reason}, retry_after={RetryAfter}s) → -32005",
                        method, decision.Reason, decision.RetryAfterSeconds);
                    AppDiagnostics.Send(decision.Reason == AdmissionDenyReason.GlobalPause
                        ? AppDiagnostics.SendResult.Paused
                        : AppDiagnostics.SendResult.Denied);
                    return RateLimitedError(request, decision.RetryAfterSeconds);
                }
            }
        }

        // 2c. Coalescing за чатом (add-team-notify): не перше повідомлення у вікні чату → у чергу, без dispatch.
        //     Admission і dedup уже відпрацювали (повтор того самого messageId не потрапить у чергу двічі).
        //     Клієнт отримує SendMessageResponse без results і з timestamp 0 = «поставлено в чергу».
        //     Зображення не об'єднуємо: черга тримає лише текст.
        if (isSendLike && !isImageSend && chatGroupId is not null && _chatCoalescer is not null && policy.TextArgName is not null)
        {
            var text = ExtractString(request, policy.TextArgName, policy.TextArgIndex);
            if (!string.IsNullOrEmpty(text)
                && _chatCoalescer.TryCoalesce(groupSend!.Value.Account, chatGroupId, text) == CoalesceDecision.Queued)
            {
                var queued = new SendMessageResponse([], 0);
                if (pendingMessageId is not null && _completeSend is not null)
                {
                    _completeSend(
                        pendingMessageId,
                        JsonSerializer.Serialize(queued, SignalCliSerializerContext.Default.SendMessageResponse),
                        dedupScope);
                }

                AppDiagnostics.Send(AppDiagnostics.SendResult.Coalesced);
                return new JsonRpcResult { RequestId = request.RequestId, Result = queued };
            }
        }

        // 3. Per-connection in-flight cap (D12) + server-wide G6-гейт до signal-cli — ЛИШЕ для не-Public
        //    методів (ping/handshake повз обидва). Обидва короткозамикають на -32005 (retry_after=1) без
        //    черги. Диспетч цільового методу — між акваєрами; principal у call-context на час виклику (V8).
        var gated = policy.Kind != RpcPolicyKind.Public;
        var inFlightHeld = false;
        var gateHeld = false;
        try
        {
            if (gated && _maxInFlight > 0)
            {
                var current = Interlocked.Increment(ref _inFlight);
                inFlightHeld = true;
                if (current > _maxInFlight)
                {
                    _logger?.LogInformation(
                        "Chokepoint: {Method} понад per-connection in-flight cap ({Max}) → -32005", method, _maxInFlight);
                    return RateLimitedError(request, 1);
                }
            }

            if (gated && _signalCliGate is not null)
            {
                if (!_signalCliGate.TryEnter())
                {
                    _logger?.LogInformation(
                        "Chokepoint: {Method} — signal-cli гейт зайнятий (G6) → -32005", method);
                    return RateLimitedError(request, 1);
                }

                gateHeld = true;
            }

            JsonRpcMessage response;
            using (SignalCallContext.Enter(_principal, resolvedAliases))
            {
                response = await base.DispatchRequestAsync(request, targetMethod, cancellationToken).ConfigureAwait(false);
            }

            // 4. Outbound-фільтр (AccountQuery) — fail-closed, лише для успішного результату.
            if (policy.Output != ReadOutputKind.None && response is JsonRpcResult result)
            {
                result.Result = ReadOutputFilter.Filter(policy.Output, _principal, result.Result, _logger);
            }

            // 4b. Send-метрика + idempotency-complete (task 3.3): успішний send-like РЕЗУЛЬТАТ (не error).
            //     Помилковий/невідомий результат → лишаємо pending-рядок (at-most-once; ретрай → -32011).
            if (isSendLike && response is JsonRpcResult sendResult)
            {
                if (pendingMessageId is not null && _completeSend is not null && sendResult.Result is SendMessageResponse sent)
                {
                    // Серіалізуємо збережений результат тим самим source-gen-контекстом → pending→done.
                    _completeSend(
                        pendingMessageId,
                        JsonSerializer.Serialize(sent, SignalCliSerializerContext.Default.SendMessageResponse),
                        dedupScope);
                }

                AppDiagnostics.Send(AppDiagnostics.SendResult.Ok);
            }

            return response;
        }
        finally
        {
            // Звільняємо у зворотному порядку; кожен — рівно раз (навіть на ранньому -32005-return).
            if (gateHeld)
                _signalCliGate!.Exit();
            if (inFlightHeld)
                Interlocked.Decrement(ref _inFlight);
        }
    }

    // Idempotency hit done (task 3.3): віддаємо збережений результат першого виклику як JsonRpcResult
    // (десеріалізований тим самим source-gen-контекстом). Порожній/null JSON → Result=null (defensive).
    private static JsonRpcResult DedupSavedResult(JsonRpcRequest request, string? savedResultJson)
    {
        SendMessageResponse? saved = string.IsNullOrEmpty(savedResultJson)
            ? null
            : JsonSerializer.Deserialize(savedResultJson, SignalCliSerializerContext.Default.SendMessageResponse);
        return new JsonRpcResult { RequestId = request.RequestId, Result = saved };
    }

    // Детермінований JSON-RPC -32005 (rate-limit) з in-band retry_after у error.data (A1: без секретів).
    private static JsonRpcError RateLimitedError(JsonRpcRequest request, int retryAfterSeconds) => new()
    {
        RequestId = request.RequestId,
        Error = new JsonRpcError.ErrorDetail
        {
            Code = (JsonRpcErrorCode)AdmissionErrorCodes.RateLimited,
            Message = AdmissionErrorCodes.RateLimitedMessage,
            Data = new RateLimitErrorData(retryAfterSeconds),
        },
    };

    private static JsonRpcError? CheckImageSend(RpcMethodPolicy policy, JsonRpcRequest request)
    {
        if (ImagePreflight.Check(request) is { } imageError)
            return imageError;

        var targets = ExtractStringList(request, policy.RecipientsArgName!, policy.RecipientsArgIndex)
            .Where(static r => !string.IsNullOrWhiteSpace(r))
            .Select(static r => r.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (targets.Count == 0 ||
            (targets.Count > 1 && targets.Exists(static r => LooksLikeGroup(r) || TeamAlias.IsAliasRecipient(r))) ||
            targets.Exists(static r => !LooksLikeGroup(r) && !TeamAlias.TryParseRecipient(r, out _) &&
                !RecipientValidator.TryNormalizeUserRecipient(r, out _, out _)))
        {
            return ImagePreflight.Refuse(
                request, "invalid_recipients", "Recipients must be exactly one valid group or one or more valid users.");
        }

        if (TextStylePreflight.Check(request, mayCoalesce: false) is not { } styleError)
            return null;
        styleError.Error!.Data ??= new SendRefusalData("invalid_text_style");
        return styleError;
    }

    // Проганяє inbound-перевірки, які МУСЯТЬ відпрацювати до dispatch: жоден малформований чи
    // неавторизований виклик не доходить до signal-cli. isGatedGroupSend=true (group-claim увімкнено,
    // shared-bot акаунт, є group-recipient) → account-guard пропускаємо (авторизація = binding, task 2.3)
    // і group-recipient'и не валідуємо як user-recipient (їх гейтить send-gate).
    private void RunInboundGuards(RpcMethodPolicy policy, JsonRpcRequest request, bool isGatedGroupSend)
    {
        // Anti-IDOR: якщо метод несе account — звіряємо його з principal (W8).
        if (policy.AccountArgName is not null)
        {
            var account = ExtractString(request, policy.AccountArgName, policy.AccountArgIndex);
            if (string.IsNullOrWhiteSpace(account))
                throw new RpcErrorException(JsonRpcErrorCode.InvalidParams, "Account cannot be empty.");

            // Shared-bot group-send: акаунт не в AllowedAccounts caller-а — авторизує group binding, не ownership.
            if (!isGatedGroupSend)
                AccountIsolationGuard.AssertAccountAllowed(_principal, account);
        }

        // D11: валідація recipient'ів до dispatch. Валідні base64 group-id не проганяємо як user-id:
        // у gated group-send їх авторизує send-gate; у звичайному send акаунт уже звірено з principal
        // (anti-IDOR вище), тож це відправка у власну групу акаунта — членство перевіряє signal-cli.
        // Раніше group-id тут відкидався як «Malformed recipient» (-32602) поза shared-bot режимом.
        if (policy.RecipientsArgName is not null)
        {
            var recipients = ExtractStringList(request, policy.RecipientsArgName, policy.RecipientsArgIndex);
            recipients = isGatedGroupSend
                ? recipients.Where(static r => !LooksLikeGroup(r) && !TeamAlias.TryParseRecipient(r, out _)).ToList()
                : recipients.Where(static r => !LooksLikeGroup(r)).ToList();
            RecipientValidator.AssertValidUserRecipients(recipients);
        }

        // D11: розмір/кодування тексту повідомлення до dispatch.
        if (policy.TextArgName is not null)
        {
            var text = ExtractString(request, policy.TextArgName, policy.TextArgIndex);
            if (text is not null && (text.Length > MaxMessageTextChars || text.Contains('\0')))
                throw new RpcErrorException(JsonRpcErrorCode.InvalidParams, "Message text is invalid or too large.");
        }
    }

    // Виявляє gated shared-bot group-send: group-claim увімкнено, метод несе account+recipients, акаунт —
    // shared-bot, і серед recipient'ів є хоча б одна валідна група. Повертає (account, groups) для async
    // send-gate; null → звичайний send-шлях (поведінка незмінна, коли фіча вимкнена).
    private (string Account, List<string> Groups, List<string> Aliases, int UserRecipientCount)? ResolveGroupSend(
        RpcMethodPolicy policy, JsonRpcRequest request)
    {
        if (_groupSendGate is null || policy.RecipientsArgName is null || policy.AccountArgName is null)
            return null;

        var account = ExtractString(request, policy.AccountArgName, policy.AccountArgIndex);
        if (string.IsNullOrWhiteSpace(account) || !_groupSendGate.IsSharedBotAccount(account))
            return null;

        var recipients = ExtractStringList(request, policy.RecipientsArgName, policy.RecipientsArgIndex);
        var groups = recipients
            .Where(LooksLikeGroup)
            .Select(static r => r.Trim())
            .ToList();

        // add-team-notify: alias-адресати (alias:<alias>). Малформований alias лишається «user-recipient»
        // і падає у RecipientValidator як -32602 (формат), а не -32007.
        var aliases = new List<string>();
        foreach (var r in recipients)
        {
            if (TeamAlias.TryParseRecipient(r, out var alias) && !aliases.Contains(alias, StringComparer.Ordinal))
                aliases.Add(alias);
        }

        var userCount = recipients.Count(static r => !LooksLikeGroup(r) && !TeamAlias.TryParseRecipient(r, out _));
        return groups.Count > 0 || aliases.Count > 0 ? (account, groups, aliases, userCount) : null;
    }

    // «Recipient — група»: валідний base64 group-id І НЕ валідний user-recipient (щоб довгий E.164/username
    // не сплутати з групою). Див. RecipientValidator.
    private static bool LooksLikeGroup(string recipient) =>
        RecipientValidator.IsValidGroupId(recipient) &&
        !RecipientValidator.TryNormalizeUserRecipient(recipient, out _, out _);

    // Дістає рядковий аргумент за іменем АБО позицією (named/positional запити) — через
    // TryGetArgumentByNameOrIndex, який робить типізовану десеріалізацію з форматтера.
    private static string? ExtractString(JsonRpcRequest request, string name, int index) =>
        request.TryGetArgumentByNameOrIndex(name, index, typeof(string), out var value) && value is string s
            ? s
            : null;

    // Дістає масив рядків (recipients). Порожній список, якщо аргумент відсутній/непарситься —
    // порожнечу/малформ обробляють валідатор і адаптер нижче.
    private static IReadOnlyList<string> ExtractStringList(JsonRpcRequest request, string name, int index)
    {
        if (!request.TryGetArgumentByNameOrIndex(name, index, typeof(List<string>), out var value) || value is null)
            return [];

        return value switch
        {
            IReadOnlyList<string> list => list,
            IEnumerable<string> seq => seq.ToList(),
            IEnumerable<object?> objs => objs.Select(static o => o?.ToString() ?? string.Empty).ToList(),
            _ => [],
        };
    }

    /// <inheritdoc />
    /// <remarks>
    /// Санітизація (3.1): усі помилки диспетчу (виняток адаптера тощо) проходять тут — замість дефолтної
    /// StreamJsonRpc-обгортки з <c>CommonErrorData</c> (стек клієнту) віддаємо generic-деталь, повний
    /// виняток логуючи на сервері.
    /// </remarks>
    protected override JsonRpcError.ErrorDetail CreateErrorDetails(JsonRpcRequest request, Exception exception) =>
        RpcErrorSanitizer.CreateDetail(exception, request?.Method, _logger);

    // Детермінований JSON-RPC error із заданими кодом/повідомленням (повне керування, без CommonErrorData).
    private static JsonRpcError Error(JsonRpcRequest request, JsonRpcErrorCode code, string message) => new()
    {
        RequestId = request.RequestId,
        Error = new JsonRpcError.ErrorDetail
        {
            Code = code,
            Message = message,
        },
    };
}
