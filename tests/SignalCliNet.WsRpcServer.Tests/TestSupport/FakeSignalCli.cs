using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.Reactive.Subjects;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using SignalCli.Extensions;
using SignalCli.Interfaces.Rpc;
using SignalCli.Interfaces.SignalCli;
using SignalCli.Models.SignalCli;
using SignalCliNet.WsRpcServer.Diagnostics;

namespace SignalCliNet.WsRpcServer.Tests.TestSupport;

/// <summary>
/// Процес signal-cli в пам'яті: справжній JSON-RPC клієнт SignalCli.NET і логування як у <c>Program</c>, а
/// stdin/stdout — канали тесту. Видно рівно ті рядки, які отримав би signal-cli, і все, що потрапило в логи.
/// </summary>
internal sealed class FakeSignalCli : IStreamPairProvider, IJsonRpcClientProvider, IAsyncDisposable
{
    private readonly Pipe _stdin = new(new PipeOptions(pauseWriterThreshold: 0));
    private readonly Pipe _stdout = new(new PipeOptions(pauseWriterThreshold: 0));
    private readonly Pipe _stderr = new();
    private readonly StreamWriter _responses;
    private readonly BehaviorSubject<StreamPair?> _pairs;
    private readonly Channel<string> _requests = Channel.CreateUnbounded<string>();
    private readonly ConcurrentQueue<string> _logs = new();
    private readonly ServiceProvider _services;

    public FakeSignalCli(int requestTimeoutSeconds = 30)
    {
        var utf8 = new UTF8Encoding(false);
        _responses = new StreamWriter(_stdout.Writer.AsStream(), utf8) { AutoFlush = true };
        _pairs = new BehaviorSubject<StreamPair?>(new StreamPair(
            new StreamWriter(_stdin.Writer.AsStream(), utf8),
            new StreamReader(_stdout.Reader.AsStream(), utf8),
            new StreamReader(_stderr.Reader.AsStream(), utf8)));
        _ = PumpRequestsAsync(new StreamReader(_stdin.Reader.AsStream(), utf8));

        var services = new ServiceCollection();
        services.AddLogging(logging => logging
            .SetMinimumLevel(LogLevel.Debug)
            .AddProvider(new QueueLoggerProvider(_logs))
            .RedactSignalCliLines());
        services.AddSignalCli(options =>
        {
            options.AppHome = AppContext.BaseDirectory;
            options.LibDirectory = "unused";
            options.SignalCliExecutable = "unused";
            options.RequestTimeoutSeconds = requestTimeoutSeconds;
        });
        services.Replace(ServiceDescriptor.Singleton<IStreamPairProvider>(this));
        _services = services.BuildServiceProvider();
        Client = _services.GetRequiredService<IJsonRpcClientFactory>().Create();
    }

    public IJsonRpcClient Client { get; }

    public IReadOnlyCollection<string> Logs => _logs;

    public bool HasUnreadRequest => _requests.Reader.TryPeek(out _);

    public StreamPair? CurrentStreamPair => _pairs.Value;

    public IObservable<StreamPair?> StreamPairChanged => _pairs;

    public ILogger<T> CreateLogger<T>() => _services.GetRequiredService<ILogger<T>>();

    public Task WaitForReadyAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    public async Task<JsonElement> ReadRequestAsync(CancellationToken cancellationToken)
    {
        using var document = JsonDocument.Parse(
            await _requests.Reader.ReadAsync(cancellationToken).AsTask().WaitAsync(TimeSpan.FromSeconds(10), cancellationToken));
        return document.RootElement.Clone();
    }

    /// <param name="request">Запит, на який відповідаємо.</param>
    /// <param name="member"><c>result</c> або <c>error</c>.</param>
    /// <param name="value">Значення поля.</param>
    public Task RespondAsync(JsonElement request, string member, object value) =>
        WriteLineAsync(JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["jsonrpc"] = "2.0", ["id"] = request.GetProperty("id"), [member] = value,
        }));

    public Task WriteLineAsync(string line) => _responses.WriteLineAsync(line);

    /// <summary>Перезапуск процесу: пара потоків зникає, усі запити в польоті скасовано.</summary>
    public void DropProcess() => _pairs.OnNext(null);

    public async ValueTask DisposeAsync()
    {
        await _stdout.Writer.CompleteAsync();
        await _stderr.Writer.CompleteAsync();
        await Client.DisposeAsync();
        await _stdin.Writer.CompleteAsync();
        await _services.DisposeAsync();
    }

    private async Task PumpRequestsAsync(StreamReader stdin)
    {
        while (await stdin.ReadLineAsync() is { } line)
            _requests.Writer.TryWrite(line);
    }

    private sealed class QueueLoggerProvider(ConcurrentQueue<string> lines) : ILoggerProvider, ILogger
    {
        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            lines.Enqueue($"{formatter(state, exception)} {exception}");

        public void Dispose()
        {
        }
    }
}
