using System.Runtime.CompilerServices;
using Moltaro.Lattice.TestSupport.Lanes;

namespace Moltaro.Lattice.PostgreSql.Tests;

internal sealed class PostgreSqlFactAttribute : FactAttribute
{
    public PostgreSqlFactAttribute([CallerFilePath] string? sourceFilePath = null, [CallerLineNumber] int sourceLineNumber = -1)
        : base(sourceFilePath, sourceLineNumber)
    {
        Skip = PostgreSqlLane.SkipReason;
    }
}
