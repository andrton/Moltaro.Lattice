using System.Runtime.ExceptionServices;
using Npgsql;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures;

// The moment the driver has read an error of the store and its caller has not heard of it: the driver then throws the error
// inside itself, and nothing else outside it shows that moment.
internal static class ReadError
{
    // Runs the call, and the action once at that moment of the first error expected. Fails when there was none, so that a
    // test whose action never ran does not pass; an exception of the call is thrown on.
    public static async Task DuringAsync(Func<PostgresException, bool> expected, Action action, Func<Task> call)
    {
        var read = 0;
        AppDomain.CurrentDomain.FirstChanceException += OnThrown;
        Exception? failure;
        try
        {
            failure = await Record.ExceptionAsync(call);
        }
        finally
        {
            AppDomain.CurrentDomain.FirstChanceException -= OnThrown;
        }

        Assert.True(read == 1, $"The driver read no such error. The call ended with {failure?.ToString() ?? "success"}");
        if (failure is not null)
        {
            ExceptionDispatchInfo.Throw(failure);
        }

        void OnThrown(object? sender, FirstChanceExceptionEventArgs thrown)
        {
            if (thrown.Exception is PostgresException error && expected(error) && Interlocked.Exchange(ref read, 1) == 0)
            {
                action();
            }
        }
    }
}
