using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Options;
using Moq;
using Nerdbank.Streams;
using SignalCli.Interfaces.Signal;
using SignalCli.Models.Signal.Message;
using SignalCliNet.WsRpcServer.Deployment;
using SignalCliNet.WsRpcServer.Security;
using SignalCliNet.WsRpcServer.Security.Admission;
using SignalCliNet.WsRpcServer.Security.Fail;
using SignalCliNet.WsRpcServer.Serialization;
using SignalCliNet.WsRpcServer.Services;
using SignalCliNet.WsRpcServer.Tests.TestSupport;
using StreamJsonRpc;
using StreamJsonRpc.Protocol;
using Xunit;

namespace SignalCliNet.WsRpcServer.Tests.Security;

/// <summary>
/// Контракт <c>sendImageMessage</c> від запиту клієнта до рядка у stdin signal-cli і до логів: справжні
/// chokepoint, адаптер, мапер помилок і JSON-RPC клієнт SignalCli.NET; несправжній лише сам процес.
/// </summary>
public sealed class SendImageMessageTests
{
    private const string Account = "+380111111111";
    private const string User = "+380222222222";
    private const string UserUuid = "8f7c0c1e-5b0a-4c55-9c53-0f3f6d1f2a10";
    private const string Group = "DXYNwFqSZ9qTG4sizURl7cvBLyYKVRtpfU69z4wlhIc=";
    private const string OtherGroup = "AAAAwFqSZ9qTG4sizURl7cvBLyYKVRtpfU69z4wlhIc=";
    private const string Text = "😀 **literal** release text\n";

    private static readonly string Png = Convert.ToBase64String(TestImages.Png());
    private static readonly string Jpeg = Convert.ToBase64String(TestImages.Jpeg());
    private static readonly string[] OneImage = [Png];

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ValidImages_GoOutInOneSendWithTextAndStyles()
    {
        await using var rpc = new Harness();
        var largest = Convert.ToBase64String(TestImages.Png(ImagePreflight.MaxImageBytes));

        var pending = rpc.CallAsync(Arguments(new[] { largest, Jpeg }, textStyle: new[] { "3:11:BOLD", "15:7:ITALIC" }));
        var request = await rpc.Cli.ReadRequestAsync(Token);
        await rpc.Cli.RespondAsync(request, "result", new { timestamp = 42L, results = Array.Empty<object>() });
        var response = Assert.IsAssignableFrom<JsonRpcResult>(await pending);

        Assert.Equal("send", request.GetProperty("method").GetString());
        var parameters = request.GetProperty("params");
        Assert.Equal(Account, parameters.GetProperty("account").GetString());
        Assert.Equal([Group], Strings(parameters, "group-id"));
        Assert.Empty(Strings(parameters, "recipient"));
        Assert.Equal(Text, parameters.GetProperty("message").GetString());
        Assert.Equal(["3:11:BOLD", "15:7:ITALIC"], Strings(parameters, "text-style"));
        Assert.Equal(
            ["data:image/png;filename=image-1.png;base64," + largest, "data:image/jpeg;filename=image-2.jpg;base64," + Jpeg],
            Strings(parameters, "attachment"));
        Assert.Equal(42L, response.GetResult<SendMessageResponse>().TimeStamp);
        Assert.False(rpc.Cli.HasUnreadRequest);
        Assert.Equal(1, rpc.Admissions);
    }

    [Fact]
    public async Task UserRecipients_AreSentWithoutGroup()
    {
        await using var rpc = new Harness();

        var pending = rpc.CallAsync(Arguments(OneImage, recipients: new[] { User }));
        var request = await rpc.Cli.ReadRequestAsync(Token);
        await rpc.Cli.RespondAsync(request, "result", new { timestamp = 42L });
        Assert.IsAssignableFrom<JsonRpcResult>(await pending);

        var parameters = request.GetProperty("params");
        Assert.Equal([User], Strings(parameters, "recipient"));
        Assert.False(parameters.TryGetProperty("group-id", out _));
    }

    [Fact]
    public async Task CapabilityProbe_IsRefusedAsInvalidImagesWithoutSideEffects()
    {
        await using var rpc = new Harness();

        await AssertRefusedAsync(rpc, new Dictionary<string, object?>
        {
            ["account"] = "", ["message"] = "", ["recipients"] = Array.Empty<string>(), ["images"] = Array.Empty<string>(),
        }, "invalid_images", "At least one image is required.");
    }

    public static TheoryData<string, object?, string> InvalidImages()
    {
        var png = TestImages.Png();
        var jpeg = TestImages.Jpeg();
        var badCrc = TestImages.Png();
        badCrc[^20] ^= 1;   // дані IDAT; CRC лишається старим
        var zeroWidth = TestImages.Jpeg();
        zeroWidth[97] = 0;   // молодший байт ширини в SOF0

        return new TheoryData<string, object?, string>
        {
            { "missing", null, "At least one image is required." },
            { "too many", new[] { Png, Png, Png }, "Too many images: at most 2 are allowed." },
            { "null item", new string?[] { Png, null }, "Image is not canonical base64." },
            { "absolute path", new[] { "/etc/passwd" }, "Image is not" },
            { "file URL", new[] { "file:///etc/passwd" }, "Image is not canonical base64." },
            { "data URI", new[] { "data:image/png;base64," + Png }, "Image is not canonical base64." },
            { "line breaks", new[] { Png.Insert(4, "\n") }, "Image is not canonical base64." },
            { "non-zero pad bits", new[] { "iVBORw0KGgp=" }, "Image is not canonical base64." },
            { "text", new[] { Convert.ToBase64String("not an image"u8) }, "Image is not a valid PNG or JPEG." },
            { "GIF", new[] { Convert.ToBase64String("GIF89a\u0001\0\u0001\0\0\0\0;"u8) }, "Image is not a valid PNG or JPEG." },
            { "PNG signature only", new[] { Convert.ToBase64String(png[..8]) }, "Image is not a valid PNG or JPEG." },
            { "truncated PNG", new[] { Convert.ToBase64String(png[..^12]) }, "Image is not a valid PNG or JPEG." },
            { "corrupt PNG", new[] { Convert.ToBase64String(badCrc) }, "Image is not a valid PNG or JPEG." },
            { "PNG with trailing data", new[] { Convert.ToBase64String([.. png, 0]) }, "Image is not a valid PNG or JPEG." },
            { "truncated JPEG", new[] { Convert.ToBase64String(jpeg[..^2]) }, "Image is not a valid PNG or JPEG." },
            { "JPEG with zero width", new[] { Convert.ToBase64String(zeroWidth) }, "Image is not a valid PNG or JPEG." },
            { "JPEG with trailing data", new[] { Convert.ToBase64String([.. jpeg, 0]) }, "Image is not a valid PNG or JPEG." },
            { "second image invalid", new[] { Png, Convert.ToBase64String("x"u8) }, "Image is not a valid PNG or JPEG." },
            {
                "one byte over the limit",
                new[] { Convert.ToBase64String(TestImages.Png(ImagePreflight.MaxImageBytes + 1)) },
                "Image is too large: at most 1 MiB is allowed."
            },
            {
                "far over the limit",
                new[] { Convert.ToBase64String(TestImages.Png(ImagePreflight.MaxImageBytes + 1000)) },
                "Image is too large: at most 1 MiB is allowed."
            },
        };
    }

    [Theory]
    [MemberData(nameof(InvalidImages), DisableDiscoveryEnumeration = true)]
    public async Task InvalidImages_AreRefusedBeforeHandoff(string name, object? images, string problem)
    {
        Assert.NotEmpty(name);
        await using var rpc = new Harness();
        await AssertRefusedAsync(rpc, Arguments(images), "invalid_images", problem);
    }

    [Theory]
    [InlineData]
    [InlineData(" ")]
    [InlineData(Group, OtherGroup)]
    [InlineData(Group, User)]
    [InlineData("bad!")]
    [InlineData(User, "+123")]
    [InlineData("alias:")]
    public async Task InvalidRecipients_AreRefusedBeforeHandoff(params string[] recipients)
    {
        await using var rpc = new Harness();
        await AssertRefusedAsync(
            rpc, Arguments(OneImage, recipients), "invalid_recipients",
            "Recipients must be exactly one valid group or one or more valid users.");
    }

    [Theory]
    [InlineData("0:2:NOT_SUPPORTED", "unsupported_text_style")]
    [InlineData("1:1:BOLD", "invalid_text_style")]
    [InlineData("0:999:BOLD", "invalid_text_style")]
    public async Task BadTextStyles_AreRefusedBeforeHandoff(string style, string reason)
    {
        await using var rpc = new Harness();
        await AssertRefusedAsync(rpc, Arguments(OneImage, textStyle: new[] { style }), reason, null);
    }

    [Fact]
    public async Task LostResponse_IsUncertain_NotRetried_AndLateLineStaysOutOfLogs()
    {
        await using var rpc = new Harness(requestTimeoutSeconds: 1);

        var pending = rpc.CallAsync(Arguments(OneImage));
        var request = await rpc.Cli.ReadRequestAsync(Token);
        AssertUncertain(await pending, FailPathErrorCodes.OutcomeUnknown);

        // Відповідь після таймауту: бібліотека пише весь рядок у Warning.
        await rpc.Cli.RespondAsync(request, "result", new
        {
            timestamp = 42L,
            results = new[] { new { recipientAddress = new { uuid = UserUuid, number = User }, groupId = Group, type = "SUCCESS" } },
        });
        await ReadRedactedEntryAsync(rpc.Cli);

        Assert.False(rpc.Cli.HasUnreadRequest);
        AssertLogsArePrivate(rpc.Cli.Logs);
    }

    [Fact]
    public async Task LateErrorResponse_KeepsIdAndCodeInLogs_WithoutContent()
    {
        await using var rpc = new Harness(requestTimeoutSeconds: 1);

        var pending = rpc.CallAsync(Arguments(OneImage));
        var request = await rpc.Cli.ReadRequestAsync(Token);
        AssertUncertain(await pending, FailPathErrorCodes.OutcomeUnknown);
        await rpc.Cli.RespondAsync(request, "error", new
        {
            code = -3, message = $"Failed to send to {User}: {Text}", data = new { groupId = Group },
        });

        var entry = await ReadRedactedEntryAsync(rpc.Cli);
        Assert.Contains($"id={request.GetProperty("id").GetString()}, error.code=-3, позиція=—, довжина=", entry, StringComparison.Ordinal);
        AssertLogsArePrivate(rpc.Cli.Logs);
    }

    [Theory]
    [InlineData("""{"id":"7","error":{"code":-1,"message":"literal +380222222222"#""", "id=7, error.code=-1, позиція=62, довжина=63.")]
    [InlineData("""literal +380222222222""", "id=—, error.code=—, позиція=0, довжина=21.")]
    [InlineData("""{"id":"+380222222222","error":{"code":"literal"}}""", "id=—, error.code=—, позиція=—, довжина=49.")]
    [InlineData("""{"id":380222222222,"error":{"code":380222222}}""", "id=—, error.code=—, позиція=—, довжина=46.")]
    [InlineData("""{"\ud800":"literal","id":8}""", "id=8, error.code=—, позиція=—, довжина=27.")]
    public async Task UnreadableLine_KeepsOnlySafeFieldsInLogs(string line, string expected)
    {
        await using var cli = new FakeSignalCli();

        await cli.WriteLineAsync(line);

        Assert.EndsWith(expected, (await ReadRedactedEntryAsync(cli)).TrimEnd(), StringComparison.Ordinal);
        AssertLogsArePrivate(cli.Logs);
        Assert.DoesNotContain(cli.Logs, static entry => entry.Contains("380222222", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ProcessRestartAfterHandoff_IsUncertain()
    {
        await using var rpc = new Harness();

        var pending = rpc.CallAsync(Arguments(OneImage));
        await rpc.Cli.ReadRequestAsync(Token);
        rpc.Cli.DropProcess();

        AssertUncertain(await pending, FailPathErrorCodes.OutcomeUnknown);
        Assert.False(rpc.Cli.HasUnreadRequest);
        AssertLogsArePrivate(rpc.Cli.Logs);
    }

    [Fact]
    public async Task UploadFailure_EchoingAttachment_LeaksNeitherToLogsNorToClient()
    {
        await using var rpc = new Harness();

        var pending = rpc.CallAsync(Arguments(OneImage));
        var request = await rpc.Cli.ReadRequestAsync(Token);
        var attachment = Strings(request.GetProperty("params"), "attachment")[0];
        await rpc.Cli.RespondAsync(request, "error", new
        {
            code = -1, message = $"{attachment}: Connection reset (IOException) {Group} {User}",
        });

        var error = AssertUncertain(await pending, RpcErrorSanitizer.InternalErrorCode);
        Assert.Equal("Upstream service error.", error.Message);
        AssertLogsArePrivate(rpc.Cli.Logs);
    }

    [Theory]
    [InlineData("""{"id":7,"params":{"method":"ping"},"method":"sendImageMessage"}""", true, "7")]
    [InlineData("""{"method":"send\u0049mageMessage","id":"a"}""", true, "\"a\"")]
    [InlineData("""{"method":"sendImageMessage"}""", true, null)]
    [InlineData("""{"method":"sendTextMessage","params":{"method":"sendImageMessage"}}""", false, null)]
    [InlineData("""{"method":"sendImageMessage","method":"sendTextMessage"}""", false, null)]
    [InlineData("""{"method":"sendTextMessage","method":"sendImageMessage"}""", false, null)]
    [InlineData("""[{"method":"sendImageMessage"}]""", false, null)]
    [InlineData("""{"method":"sendImageMessage"} {}""", false, null)]
    [InlineData("""{"method":"sendImageMessage","params":{""", false, null)]
    public void LargerFrameLimit_AppliesOnlyToImageRequests(string frame, bool expected, string? expectedId)
    {
        Assert.Equal(expected, ImagePreflight.IsImageRequest(Encoding.UTF8.GetBytes(frame), out var id));
        if (expected)
            Assert.Equal(expectedId, id?.GetRawText());
    }

    private static Dictionary<string, object?> Arguments(
        object? images, object? recipients = null, object? textStyle = null) => new()
    {
        ["account"] = Account,
        ["recipients"] = recipients ?? new[] { Group },
        ["message"] = Text,
        ["textStyle"] = textStyle,
        ["images"] = images,
    };

    private static async Task AssertRefusedAsync(
        Harness rpc, Dictionary<string, object?> arguments, string reason, string? problem)
    {
        var error = Assert.IsAssignableFrom<JsonRpcError>(await rpc.CallAsync(arguments)).Error!;

        Assert.Equal(JsonRpcErrorCode.InvalidParams, error.Code);
        var data = Assert.IsType<JsonElement>(error.GetData(typeof(JsonElement)));
        Assert.Equal(reason, data.GetProperty("reason").GetString());
        Assert.False(data.GetProperty("handoff").GetBoolean());
        if (problem is not null)
        {
            Assert.StartsWith(problem, error.Message, StringComparison.Ordinal);
            Assert.EndsWith("No message was sent.", error.Message, StringComparison.Ordinal);
        }

        Assert.Equal(0, rpc.Admissions);
        Assert.False(rpc.Cli.HasUnreadRequest);
        AssertLogsArePrivate(rpc.Cli.Logs);
    }

    private static JsonRpcError.ErrorDetail AssertUncertain(JsonRpcMessage response, int code)
    {
        var error = Assert.IsAssignableFrom<JsonRpcError>(response).Error!;
        Assert.Equal(code, (int)error.Code);
        Assert.False(error.GetData(typeof(JsonElement)) is JsonElement { ValueKind: JsonValueKind.Object });
        return error;
    }

    private static void AssertLogsArePrivate(IReadOnlyCollection<string> logs)
    {
        string[] secrets = [Png[..32], "literal", Group[..20], Account, User, UserUuid, "data:image"];
        Assert.DoesNotContain(logs, line => secrets.Any(secret => line.Contains(secret, StringComparison.Ordinal)));
    }

    private static string[] Strings(JsonElement parent, string name) =>
        parent.GetProperty(name).EnumerateArray().Select(static item => item.GetString()!).ToArray();

    private static async Task<string> ReadRedactedEntryAsync(FakeSignalCli cli)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        while (true)
        {
            if (cli.Logs.FirstOrDefault(static line => line.Contains("вміст рядка приховано", StringComparison.Ordinal)) is { } entry)
                return entry;
            await Task.Delay(10, timeout.Token);
        }
    }

    private sealed class Harness : IAsyncDisposable
    {
        private readonly AuthorizingSignalJsonRpc _server;
        private readonly HeaderDelimitedMessageHandler _client;

        public Harness(int requestTimeoutSeconds = 30)
        {
            Cli = new FakeSignalCli(requestTimeoutSeconds);
            var (clientStream, serverStream) = FullDuplexStream.CreatePair();
            _server = new AuthorizingSignalJsonRpc(
                new HeaderDelimitedMessageHandler(serverStream, serverStream, Formatter()),
                new SignalPrincipal("user", isAdmin: false, hasFullAccess: false, [Account], []),
                new SignalRpcPolicyRegistry(),
                Cli.CreateLogger<AuthorizingSignalJsonRpc>(),
                admitSends: _ =>
                {
                    Admissions++;
                    return AdmissionDecision.Allow;
                });
            _server.AddLocalRpcTarget(
                new SignalMessageRpcAdapter(
                    Mock.Of<ISignalMessage>(MockBehavior.Strict),
                    Cli,
                    new UpstreamSendFailureMapper(
                        new NoopGlobalPauseGate(), Options.Create(new GlobalPauseOptions()),
                        Cli.CreateLogger<UpstreamSendFailureMapper>()),
                    Cli.CreateLogger<SignalMessageRpcAdapter>()),
                new JsonRpcTargetOptions { MethodNameTransform = CommonMethodNameTransforms.CamelCase });
            _server.StartListening();
            _client = new HeaderDelimitedMessageHandler(clientStream, clientStream, Formatter());
        }

        public FakeSignalCli Cli { get; }

        public int Admissions { get; private set; }

        public async Task<JsonRpcMessage> CallAsync(Dictionary<string, object?> arguments)
        {
            var id = new RequestId(41);
            await _client.WriteAsync(
                new JsonRpcRequest { RequestId = id, Method = "sendImageMessage", NamedArguments = arguments }, Token);
            var response = (await _client.ReadAsync(Token).AsTask().WaitAsync(TimeSpan.FromSeconds(20), Token))!;
            Assert.Equal(id, Assert.IsAssignableFrom<IJsonRpcMessageWithId>(response).RequestId);
            return response;
        }

        public async ValueTask DisposeAsync()
        {
            _server.Dispose();
            await _client.DisposeAsync();
            await Cli.DisposeAsync();
        }

        private static SystemTextJsonFormatter Formatter()
        {
            var formatter = new SystemTextJsonFormatter();
            formatter.JsonSerializerOptions.PropertyNameCaseInsensitive = true;
            formatter.JsonSerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
            formatter.JsonSerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
            formatter.JsonSerializerOptions.TypeInfoResolver = JsonTypeInfoResolver.Combine(
                SignalCliSerializerContext.Default, new DefaultJsonTypeInfoResolver());
            return formatter;
        }
    }
}
