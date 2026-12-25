namespace Moltaro.Lattice.PostgreSql.Tests.Failures;

// Where a store refuses a call (StoreRefusal): at the control row, whose update also checks the leadership of a commit, at the
// first rows it writes, at the last statement before its COMMIT, or at the COMMIT itself.
internal enum RefusedAtEnum
{
    ControlRow,
    FirstRows,
    LastStatement,
    Commit,
}
