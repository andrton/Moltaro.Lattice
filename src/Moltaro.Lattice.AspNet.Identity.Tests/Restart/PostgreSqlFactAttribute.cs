using System.Runtime.CompilerServices;

namespace Moltaro.Lattice.AspNet.Identity.Tests.Restart;

// A test of the PostgreSQL lane: it runs with LATTICE_TEST_POSTGRES set to a connection string, and
// is skipped without it, as every test of the lane is.
internal sealed class PostgreSqlFactAttribute : FactAttribute
{
    public PostgreSqlFactAttribute([CallerFilePath] string? sourceFilePath = null, [CallerLineNumber] int sourceLineNumber = -1)
        : base(sourceFilePath, sourceLineNumber)
    {
        Skip = string.IsNullOrWhiteSpace(ConnectionString) ? "the lane is not enabled" : null;
    }

    public static string? ConnectionString => Environment.GetEnvironmentVariable("LATTICE_TEST_POSTGRES");
}
