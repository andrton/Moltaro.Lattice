using System.Diagnostics.Tracing;

namespace Moltaro.Lattice.Engine.Tests.Replication.Connections;

// Ends the first receive, the first send or the connect of a socket by its token just as it begins, on Windows. For it .NET
// makes its event arguments after it has looked at the token, and says so in its diagnostic events on the thread that
// begins it: there the source given is cancelled. The operation is then posted and cancelled at once, and this holds the
// thread for a moment, so that the end comes in before .NET has set the operation up.
internal sealed class CancelledBegin(CancellationTokenSource source) : EventListener
{
    // Why a test of such an end skips elsewhere.
    public const string OnlyWindows = "The operation is cancelled as it begins by an event that .NET writes on Windows.";

    private static readonly TimeSpan Hold = TimeSpan.FromMilliseconds(20);

    private readonly int _thread = Environment.CurrentManagedThreadId;

    protected override void OnEventSourceCreated(EventSource eventSource)
    {
        if (eventSource.Name == "Private.InternalDiagnostics.System.Net.Sockets")
        {
            EnableEvents(eventSource, EventLevel.Informational);
        }
    }

    // Runs on the thread that writes the event, also for the sockets of the tests that run beside this one.
    protected override void OnEventWritten(EventWrittenEventArgs eventData)
    {
        if (Environment.CurrentManagedThreadId != _thread || eventData.Payload is not [.., string message])
        {
            return;
        }

        if (message.StartsWith("new PreAllocatedOverlapped", StringComparison.Ordinal))
        {
            source.Cancel();
        }
        else if (message == "Socket operation canceled.")
        {
            Thread.Sleep(Hold);
        }
    }
}
