using System.Text.Json.Serialization;
using SignalCli.Models.Signal.Accounts;
using SignalCli.Models.Signal.Devices;
using SignalCli.Models.Signal.Events;
using SignalCli.Models.Signal.Message;
using SignalCliNet.WsRpcServer.Model;
using SignalCliNet.WsRpcServer.Security;
using SignalCliNet.WsRpcServer.Security.Admission;
using WsRpcServer;
using WsRpcServer.Events;


namespace SignalCliNet.WsRpcServer.Serialization;

/// <summary>
/// Source-generated JSON serialization context for better performance and AOT compatibility
/// </summary>
/// <remarks>
/// A1 (secret-DTO): будь-який тип, доданий сюди [JsonSerializable], серіалізується source-gen-ом. Тому
/// ЖОДНА серіалізовна властивість не сміє нести секрет (token/secret/signature/pepper/privatekey) без
/// явного <c>[JsonIgnore]</c> — інакше плейнтекст-секрет витече на дріт. Це пінить guard-тест
/// <c>SerializerContextSecretGuardTests</c> (рефлексія по зареєстрованих тут типах). Плейнтекст-токени
/// (authenticate/pop.prove ack) свідомо НЕ проходять через цей серіалізатор — їх пишуть вручну
/// Utf8JsonWriter-ом у сесії.
/// </remarks>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = false)]
[JsonSerializable(typeof(RpcNotification))]
[JsonSerializable(typeof(HandshakeResponse))]
[JsonSerializable(typeof(ApiVersionRequirement))]
[JsonSerializable(typeof(RateLimitErrorData))]
[JsonSerializable(typeof(SendRefusalData))]
[JsonSerializable(typeof(ListAccountsResponse))]
[JsonSerializable(typeof(SyncAccountsResponse))]
[JsonSerializable(typeof(StartLinkResponse))]
[JsonSerializable(typeof(StartLinkSessionResponse))]
[JsonSerializable(typeof(FinishLinkResponse))]
[JsonSerializable(typeof(SendMessageResponse))]
// Параметри `send` до signal-cli для sendImageMessage.
[JsonSerializable(typeof(SendMessageFullParameters))]
[JsonSerializable(typeof(TextMessageEventArgs))]
[JsonSerializable(typeof(ReactionEventArgs))]
[JsonSerializable(typeof(AttachmentEventArgs))]
[JsonSerializable(typeof(StickerEventArgs))]
[JsonSerializable(typeof(TypingEventArgs))]
[JsonSerializable(typeof(ReceiptEventArgs))]
[JsonSerializable(typeof(SyncEventArgs))]
[JsonSerializable(typeof(SignalEventTypes))]
[JsonSerializable(typeof(Dictionary<int, string>))]
// add-invites-admin (секція 2): non-secret admin-відповідь. CreateInviteResponse НЕ реєструємо тут —
// вона несе плейнтекст-код (A1, reflection-fallback, як RedeemInviteResponse).
[JsonSerializable(typeof(RevokeIdentityResponse))]
// add-group-claim-receive (секція 2): non-secret group-claim відповіді. GroupClaimResponse НЕ реєструємо —
// вона несе плейнтекст-код (A1, reflection-fallback, як CreateInviteResponse).
[JsonSerializable(typeof(ListBindingsResponse))]
[JsonSerializable(typeof(GroupBindingInfo))]
[JsonSerializable(typeof(RevokeBindingResponse))]
// add-team-notify: non-secret відповіді команд (без кодів інвайтів і PII — лише id/ролі/лічильники).
[JsonSerializable(typeof(CreateTeamResponse))]
[JsonSerializable(typeof(ListTeamsResponse))]
[JsonSerializable(typeof(TeamMemberInfo))]
[JsonSerializable(typeof(ListTeamMembersResponse))]
[JsonSerializable(typeof(ListTeamBindingsResponse))]
// add-ops-observability: app-level notification payloads (heartbeat + pause-state) — БЕЗ секретів/PII (A1).
[JsonSerializable(typeof(HeartbeatNotification))]
[JsonSerializable(typeof(PauseStateNotification))]
public partial class SignalCliSerializerContext : JsonSerializerContext
{
}