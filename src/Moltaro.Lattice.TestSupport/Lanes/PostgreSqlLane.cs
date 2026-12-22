using System.Data.Common;
using Moltaro.Lattice.TestSupport.Concurrency;

namespace Moltaro.Lattice.TestSupport.Lanes;

// The PostgreSQL lane: its tests run when the variable holds a connection string, and are skipped without it.
internal static class PostgreSqlLane
{
    public const string Variable = "LATTICE_TEST_POSTGRES";

    // Opening a connection is a wait of a test like any other, bounded by TestWait.Bound rather than by the 15
    // seconds Npgsql gives it: on a busy server a backend can take longer than that to start.
    public static string? ConnectionString
    {
        get
        {
            var configured = Configured;
            if (configured is null)
            {
                return null;
            }

            var builder = new DbConnectionStringBuilder { ConnectionString = configured };
            builder["Timeout"] = (int)TestWait.Bound.TotalSeconds;
            return builder.ConnectionString;
        }
    }

    // Decided on the variable as it is, so that a malformed string fails a test of the lane, not test discovery.
    public static string? SkipReason => Configured is null ? "the lane is not enabled" : null;

    private static string? Configured
    {
        get
        {
            var configured = Environment.GetEnvironmentVariable(Variable);
            return string.IsNullOrWhiteSpace(configured) ? null : configured;
        }
    }
}
