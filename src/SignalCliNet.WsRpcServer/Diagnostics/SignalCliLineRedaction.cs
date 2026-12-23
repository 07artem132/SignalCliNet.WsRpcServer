using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace SignalCliNet.WsRpcServer.Diagnostics;

/// <summary>
/// Прибирає з логів сирі рядки signal-cli. SignalCli.NET пише їх цілком на Debug..Error, коли відповідь
/// прийшла після таймауту чи не розібралась, а в рядку можуть бути отримувачі, group-id або саме зображення.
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
            if (logLevel > LogLevel.Trace && CarriesRawLine(state))
            {
                inner.Log(
                    logLevel, eventId, "signal-cli: {Event} — вміст рядка приховано ({ExceptionType}).",
                    eventId.Name, exception?.GetType().Name ?? "без винятку");
                return;
            }

            inner.Log(logLevel, eventId, state, exception, formatter);
        }

        // Розпізнаємо за полями шаблону, а не за номерами подій: номери можуть змінитися з версією пакета.
        private static bool CarriesRawLine<TState>(TState state)
        {
            if (state is not IReadOnlyList<KeyValuePair<string, object?>> values)
                return false;

            for (var i = 0; i < values.Count; i++)
            {
                if (values[i].Key is "Line" or "Json")
                    return true;
            }

            return false;
        }
    }
}
