using System.Runtime.CompilerServices;

namespace Moltaro.Lattice.PostgreSql.Tests;

internal sealed class PostgreSqlTheoryAttribute : TheoryAttribute
{
    public PostgreSqlTheoryAttribute([CallerFilePath] string? sourceFilePath = null, [CallerLineNumber] int sourceLineNumber = -1)
        : base(sourceFilePath, sourceLineNumber)
    {
        Skip = PostgreSqlDatabase.Enabled ? null : "the lane is not enabled";
    }
}
