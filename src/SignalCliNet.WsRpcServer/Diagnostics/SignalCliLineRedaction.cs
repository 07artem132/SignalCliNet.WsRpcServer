using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace SignalCliNet.WsRpcServer.Diagnostics;

/// <summary>
/// Прибирає з логів сирі рядки signal-cli. SignalCli.NET пише їх цілком на Debug..Error, коли відповідь
/// прийшла після таймауту чи не розібралась, а в рядку можуть бути отримувачі, group-id або саме зображення.
/// Для діагностики лишаються id запиту, error.code, позиція помилки розбору й довжина рядка; error.message — ні.
/// Рівень Trace не змінюється: це свідоме ввімкнення оператором.
/// </summary>
internal static class SignalCliLineRedaction
{
    private const string Category = "SignalCli.Services.Rpc.JsonRpcClient";

    internal static ILoggingBuilder RedactSignalCliLines(this ILoggingBuilder logging)
    {
        logging.Services.TryAddSingleton<LoggerFactory>();
        logging.Services.Replace(ServiceDescriptor.Singleton<ILoggerFactory, RedactingLoggerFactory>());
        return logging;
    }

    private sealed class RedactingLoggerFactory(LoggerFactory inner) : ILoggerFactory
    {
        public ILogger CreateLogger(string categoryName)
        {
            var logger = inner.CreateLogger(categoryName);
            return categoryName == Category ? new RedactingLogger(logger) : logger;
        }

        public void AddProvider(ILoggerProvider provider) => inner.AddProvider(provider);

        // inner належить контейнеру — він його й звільнить.
        public void Dispose()
        {
        }
    }

    private sealed class RedactingLogger(ILogger inner) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => inner.BeginScope(state);

        public bool IsEnabled(LogLevel logLevel) => inner.IsEnabled(logLevel);

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel > LogLevel.Trace && FindRawLine(state) is { } line)
            {
                var (id, code) = ReadSafeFields(line);
                inner.Log(
                    logLevel, eventId,
                    "signal-cli: {Event} — вміст рядка приховано ({ExceptionType}); id={RequestId}, " +
                    "error.code={ErrorCode}, позиція={Position}, довжина={Length}.",
                    eventId.Name, exception?.GetType().Name ?? "без винятку", id ?? (object)"—", code ?? (object)"—",
                    (exception as JsonException)?.BytePositionInLine ?? (object)"—", line.Length);
                return;
            }

            inner.Log(logLevel, eventId, state, exception, formatter);
        }

        // Розпізнаємо за полями шаблону, а не за номерами подій: номери можуть змінитися з версією пакета.
        private static string? FindRawLine<TState>(TState state)
        {
            if (state is not IReadOnlyList<KeyValuePair<string, object?>> values)
                return null;

            for (var i = 0; i < values.Count; i++)
            {
                if (values[i].Key is "Line" or "Json")
                    return values[i].Value?.ToString() ?? string.Empty;
            }

            return null;
        }

        // Потокове читання дає id і код навіть із рядка, що обривається далі. Беремо лише очікувану форму: id —
        // лічильник SignalCli.NET до 9 цифр (номер телефону довший), код — від'ємний код JSON-RPC чи signal-cli.
        // Порівнюємо сирі байти: ValueTextEquals кидає виняток на зіпсованих escape-послідовностях.
        private static (int? Id, int? Code) ReadSafeFields(string line)
        {
            int? id = null;
            int? code = null;
            var inError = false;
            var reader = new Utf8JsonReader(
                Encoding.UTF8.GetBytes(line),
                new JsonReaderOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            try
            {
                while (reader.Read())
                {
                    if (reader.TokenType != JsonTokenType.PropertyName)
                        continue;

                    if (reader.CurrentDepth == 1)
                    {
                        inError = reader.ValueSpan.SequenceEqual("error"u8);
                        if (reader.ValueSpan.SequenceEqual("id"u8) && reader.Read() &&
                            reader.TokenType is JsonTokenType.String or JsonTokenType.Number &&
                            reader.ValueSpan.Length <= 9 &&
                            int.TryParse(reader.ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var number))
                            id = number;
                    }
                    else if (inError && reader.CurrentDepth == 2 && reader.ValueSpan.SequenceEqual("code"u8) &&
                        reader.Read() && reader.TokenType == JsonTokenType.Number &&
                        reader.TryGetInt32(out var value) && value is < 0 and >= -32768)
                    {
                        code = value;
                    }
                }
            }
            catch (JsonException)
            {
                // Рядок не розібрався до кінця — лишається те, що прочитано до помилки.
            }

            return (id, code);
        }
    }
}
