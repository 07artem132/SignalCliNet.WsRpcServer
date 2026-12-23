using System.Buffers;
using System.Buffers.Binary;
using System.Buffers.Text;
using System.IO.Hashing;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using StreamJsonRpc;
using StreamJsonRpc.Protocol;

namespace SignalCliNet.WsRpcServer.Security;

/// <summary>
/// The <c>error.data</c> payload of a refusal made BEFORE the message is handed to signal-cli. Its presence
/// tells the client that nothing was sent, so it is never attached to an error raised after dispatch.
/// </summary>
/// <param name="Reason">Stable machine-readable refusal reason.</param>
public sealed record SendRefusalData([property: JsonPropertyName("reason")] string Reason)
{
    /// <summary>Always <c>false</c>: the message was not handed to signal-cli.</summary>
    [JsonPropertyName("handoff")]
    public bool Handoff => false;
}

/// <summary>
/// Межі й перевірки <c>sendImageMessage</c>. Зображення приходять лише як канонічний base64 і визначаються за
/// вмістом: шлях, URL чи data URI від клієнта не є base64, тож до signal-cli не потрапляють.
/// </summary>
internal static class ImagePreflight
{
    internal const string Method = "sendImageMessage";
    internal const int MaxImages = 2;
    internal const int MaxImageBytes = 1024 * 1024;

    /// <summary>Стеля кадру лише для цього методу; <c>Server:MaxMessageSizeBytes</c> для решти не змінюється.</summary>
    internal const int MaxRequestBytes = 3 * 1024 * 1024;

    private const int MaxEncodedChars = (MaxImageBytes + 2) / 3 * 4;

    internal static JsonRpcError? Check(JsonRpcRequest request)
    {
        // Аргумент іншого типу сюди не доходить: StreamJsonRpc відхиляє такий виклик ще до dispatch.
        request.TryGetArgumentByNameOrIndex("images", 5, typeof(string[]), out var images);
        return FindProblem(images as string[]) is { } problem ? Refuse(request, "invalid_images", problem) : null;
    }

    internal static JsonRpcError Refuse(JsonRpcRequest request, string reason, string problem) => new()
    {
        RequestId = request.RequestId,
        Error = new JsonRpcError.ErrorDetail
        {
            Code = JsonRpcErrorCode.InvalidParams,
            Message = RefusalMessage(problem),
            Data = new SendRefusalData(reason),
        },
    };

    internal static string RefusalMessage(string problem) => $"{problem} No message was sent.";

    /// <summary>
    /// Data URI для signal-cli з уже перевіреного зображення. Ім'я файлу генерує сервер.
    /// </summary>
    internal static string ToDataUri(string image, int index)
    {
        // Сигнатури у base64: JPEG (FF D8 FF) завжди починається з "/9j/", PNG — з "iVBORw0KGgo".
        var (type, extension) = image.StartsWith("/9j/", StringComparison.Ordinal) ? ("jpeg", "jpg") : ("png", "png");
        return $"data:image/{type};filename=image-{index + 1}.{extension};base64,{image}";
    }

    /// <summary>
    /// Чи кадр — запит <c>sendImageMessage</c>: об'єкт із рівно одним <c>method</c>. Не виділяє пам'яті під
    /// вміст. <paramref name="id"/> — скалярний id запиту або <c>null</c>.
    /// </summary>
    internal static bool IsImageRequest(ReadOnlySpan<byte> frame, out JsonElement? id)
    {
        id = null;
        try
        {
            var reader = new Utf8JsonReader(frame);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
                return false;

            var matched = false;
            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                if (reader.ValueTextEquals("method"u8))
                {
                    if (matched || !reader.Read() || reader.TokenType != JsonTokenType.String ||
                        !reader.ValueTextEquals(Method))
                        return false;
                    matched = true;
                }
                else if (reader.ValueTextEquals("id"u8))
                {
                    reader.Read();
                    if (reader.TokenType is JsonTokenType.String or JsonTokenType.Number)
                        id = JsonElement.ParseValue(ref reader);
                    else if (reader.TokenType != JsonTokenType.Null)
                        return false;
                }
                else
                {
                    reader.Skip();
                }
            }

            // Хвіст після об'єкта Read() відкидає винятком.
            return matched && !reader.Read();
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string? FindProblem(string[]? images)
    {
        if (images is not { Length: > 0 })
            return "At least one image is required.";
        if (images.Length > MaxImages)
            return "Too many images: at most 2 are allowed.";

        foreach (var image in images)
        {
            if (FindProblem(image) is { } problem)
                return problem;
        }

        return null;
    }

    private static string? FindProblem(string? image)
    {
        if (image?.Length > MaxEncodedChars)
            return "Image is too large: at most 1 MiB is allowed.";
        if (string.IsNullOrEmpty(image) || !Base64.IsValid(image, out var size) || image.Length != (size + 2) / 3 * 4)
            return "Image is not canonical base64.";
        if (size > MaxImageBytes)
            return "Image is too large: at most 1 MiB is allowed.";

        var buffer = ArrayPool<byte>.Shared.Rent(size);
        try
        {
            if (!Convert.TryFromBase64String(image, buffer, out _) || !HasZeroPadBits(image, buffer.AsSpan(0, size)))
                return "Image is not canonical base64.";
            var bytes = buffer.AsSpan(0, size);
            return IsPng(bytes) || IsJpeg(bytes) ? null : "Image is not a valid PNG or JPEG.";
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    // Java-декодер у signal-cli може трактувати ненульові біти доповнення інакше, тож приймаємо лише канонічний
    // запис: останній блок мусить збігтися з власним кодуванням.
    private static bool HasZeroPadBits(string image, ReadOnlySpan<byte> bytes)
    {
        var tail = bytes[((bytes.Length - 1) / 3 * 3)..];
        Span<char> block = stackalloc char[4];
        return Convert.TryToBase64Chars(tail, block, out _) && image.AsSpan(image.Length - 4).SequenceEqual(block);
    }

    private static bool IsPng(ReadOnlySpan<byte> bytes)
    {
        ReadOnlySpan<byte> signature = [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A];
        if (!bytes.StartsWith(signature))
            return false;

        var rest = bytes[signature.Length..];
        var hasHeader = false;
        var hasImageData = false;
        while (rest.Length >= 12)
        {
            var length = BinaryPrimitives.ReadUInt32BigEndian(rest);
            if (length > rest.Length - 12)
                return false;

            var end = 8 + (int)length;
            var type = rest[4..8];
            var data = rest[8..end];
            if (Crc32.HashToUInt32(rest[4..end]) != BinaryPrimitives.ReadUInt32BigEndian(rest[end..]))
                return false;
            rest = rest[(end + 4)..];

            // IHDR — рівно один і перший.
            if (type.SequenceEqual("IHDR"u8) == hasHeader)
                return false;
            if (!hasHeader)
            {
                if (!IsPngHeader(data))
                    return false;
                hasHeader = true;
            }
            else if (type.SequenceEqual("IDAT"u8))
            {
                hasImageData |= length > 0;
            }
            else if (type.SequenceEqual("IEND"u8))
            {
                return hasImageData && length == 0 && rest.IsEmpty;
            }
        }

        return false;
    }

    private static bool IsPngHeader(ReadOnlySpan<byte> data) =>
        data.Length == 13 &&
        BinaryPrimitives.ReadInt32BigEndian(data) > 0 &&
        BinaryPrimitives.ReadInt32BigEndian(data[4..]) > 0 &&
        data[10] == 0 && data[11] == 0 && data[12] <= 1 &&
        data[9] switch
        {
            0 => data[8] is 1 or 2 or 4 or 8 or 16,
            2 or 4 or 6 => data[8] is 8 or 16,
            3 => data[8] is 1 or 2 or 4 or 8,
            _ => false,
        };

    // Обхід маркерів: SOI, сегменти з довжинами, SOF з ненульовими розмірами, скан(и), EOI останнім.
    private static bool IsJpeg(ReadOnlySpan<byte> bytes)
    {
        if (!bytes.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF]))
            return false;

        var rest = bytes[2..];
        var hasFrame = false;
        var hasScan = false;
        while (rest.Length >= 2 && rest[0] == 0xFF)
        {
            var marker = rest[1];
            if (marker == 0xFF)   // байт-заповнювач перед маркером
            {
                rest = rest[1..];
                continue;
            }

            if (marker == 0xD9)
                return hasScan && rest.Length == 2;
            if (marker is < 0xC0 or (>= 0xD0 and <= 0xD8) || rest.Length < 4)
                return false;

            var length = BinaryPrimitives.ReadUInt16BigEndian(rest[2..]);
            if (length < 2 || length > rest.Length - 2)
                return false;

            var segment = rest.Slice(4, length - 2);
            rest = rest[(length + 2)..];
            if (marker is >= 0xC0 and <= 0xCF and not (0xC4 or 0xC8 or 0xCC))
            {
                if (segment.Length < 9 ||
                    BinaryPrimitives.ReadUInt16BigEndian(segment[1..]) == 0 ||
                    BinaryPrimitives.ReadUInt16BigEndian(segment[3..]) == 0)
                    return false;
                hasFrame = true;
            }
            else if (marker == 0xDA)
            {
                var scan = ScanLength(rest);
                if (!hasFrame || scan == 0)
                    return false;
                hasScan = true;
                rest = rest[scan..];
            }
        }

        return false;
    }

    // Довжина entropy-даних до наступного маркера: FF00 — екранований байт, FFD0..FFD7 — restart.
    private static int ScanLength(ReadOnlySpan<byte> data)
    {
        var position = 0;
        while (data[position..].IndexOf((byte)0xFF) is >= 0 and var offset)
        {
            position += offset;
            if (position + 1 >= data.Length || data[position + 1] is not (0x00 or (>= 0xD0 and <= 0xD7)))
                return position;
            position += 2;
        }

        return data.Length;
    }
}
