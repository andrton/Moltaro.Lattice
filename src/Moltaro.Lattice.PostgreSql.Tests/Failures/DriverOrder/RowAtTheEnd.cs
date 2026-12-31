using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures.DriverOrder;

// Holds the two threads of a batch of Npgsql in the order in which 10.0.3 waits for itself over a row: the row is read after the
// thread that sends has marked their connection broken, and before that thread asks whether it is. Npgsql logs at both places:
// the notices that NetworkProxy.JoinAnswers puts behind the first two answers, and the cleanup of the reader by the thread
// that sends. This is its logger until it is disposed. No wait is longer than Bound.
internal sealed class RowAtTheEnd : ILoggerFactory, ILogger
{
    public const string Notice = "an answer has ended";

    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    // Far longer than the thread that sends takes to ask.
    private static readonly TimeSpan Asking = TimeSpan.FromMilliseconds(200);

    private readonly Action _cut;
    private readonly ManualResetEventSlim _cleaning = new();
    private readonly ManualResetEventSlim _answered = new();
    private int _notices;
    private volatile bool _cleanedFirst;
    private volatile bool _answeredThen;
    private volatile bool _disposed;

    // The cut ends the connection, once its first answer has been read.
    public RowAtTheEnd(Action cut)
    {
        _cut = cut;
        NpgsqlLoggingConfiguration.InitializeLogging(this);
    }

    // Whether the threads met in that order.
    public bool Met => _cleanedFirst && _answeredThen;

    public ILogger CreateLogger(string categoryName) => this;

    public void AddProvider(ILoggerProvider provider)
    {
    }

    // The connection strings used meanwhile keep this logger, which is silent from here on.
    public void Dispose()
    {
        _disposed = true;
        NpgsqlLoggingConfiguration.InitializeLogging(NullLoggerFactory.Instance);
    }

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    // Neither message is of a higher level.
    public bool IsEnabled(LogLevel logLevel) => !_disposed && logLevel <= LogLevel.Debug;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        if (eventId.Name == "ReceivedNotice" && formatter(state, exception).Contains(Notice))
        {
            if (Interlocked.Increment(ref _notices) == 1)
            {
                _cut();
                _cleanedFirst = _cleaning.Wait(Bound);
            }
            else
            {
                _answered.Set();
                Thread.Sleep(Asking);
            }
        }
        else if (eventId.Name == "ReaderCleanup" && Volatile.Read(ref _notices) == 1 && !_cleaning.IsSet)
        {
            _cleaning.Set();
            _answeredThen = _answered.Wait(Bound);
        }
    }
}
