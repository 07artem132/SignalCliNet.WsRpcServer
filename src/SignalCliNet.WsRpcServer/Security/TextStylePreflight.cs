using System.Globalization;
using StreamJsonRpc;
using StreamJsonRpc.Protocol;

namespace SignalCliNet.WsRpcServer.Security;

internal static class TextStylePreflight
{
    private static readonly object UnsupportedData = new { reason = "unsupported_text_style", handoff = false };

    internal static JsonRpcError? Check(JsonRpcRequest request, bool mayCoalesce)
    {
        try
        {
            if (!request.TryGetArgumentByNameOrIndex("textStyle", 4, typeof(string[]), out var argument) || argument is null)
                return null;
            if (argument is not string[] styles)
                return Invalid(request);
            if (styles.Length == 0)
                return null;

            if (!request.TryGetArgumentByNameOrIndex("message", 2, typeof(string), out var body) ||
                body is not string message || styles.Length > message.Length)
                return Invalid(request);

            var ranges = styles.Length > 1 ? new (int Start, int End)[styles.Length] : null;
            var unsupported = mayCoalesce;
            for (var i = 0; i < styles.Length; i++)
            {
                var range = styles[i].AsSpan();
                var first = range.IndexOf(':');
                if (first <= 0)
                    return Invalid(request);
                var rest = range[(first + 1)..];
                var second = rest.IndexOf(':');
                if (second <= 0 || second == rest.Length - 1 ||
                    !TryReadOffset(range[..first], out var start) ||
                    !TryReadOffset(rest[..second], out var length) ||
                    start > message.Length || length <= 0 || length > message.Length - start)
                    return Invalid(request);

                var end = start + length;
                if (SplitsSurrogate(message, start) || SplitsSurrogate(message, end))
                    return Invalid(request);

                var style = rest[(second + 1)..];
                if (style.Contains(':'))
                    return Invalid(request);
                unsupported |= style is not ("BOLD" or "ITALIC" or "SPOILER" or "STRIKETHROUGH" or "MONOSPACE");
                if (ranges is not null)
                    ranges[i] = (start, end);
            }

            if (ranges is not null)
            {
                Array.Sort(ranges);
                for (var i = 1; i < ranges.Length; i++)
                {
                    if (ranges[i].Start < ranges[i - 1].End)
                        return Invalid(request);
                }
            }

            // Після dispatch результат може бути невідомий, тому цей маркер створюємо лише тут.
            return unsupported ? Invalid(request, UnsupportedData) : null;
        }
        catch (RpcArgumentDeserializationException)
        {
            return Invalid(request);
        }
    }

    private static bool TryReadOffset(ReadOnlySpan<char> value, out int offset) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out offset) && value[^1] != '\0';

    private static bool SplitsSurrogate(string message, int index) =>
        index > 0 && index < message.Length && char.IsSurrogatePair(message[index - 1], message[index]);

    private static JsonRpcError Invalid(JsonRpcRequest request, object? data = null) => new()
    {
        RequestId = request.RequestId,
        Error = new JsonRpcError.ErrorDetail
        {
            Code = JsonRpcErrorCode.InvalidParams,
            Message = data is null ? "Invalid text style ranges." : "Text styles are not supported for this send.",
            Data = data,
        },
    };
}
