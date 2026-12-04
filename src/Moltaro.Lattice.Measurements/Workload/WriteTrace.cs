using Moltaro.Lattice.Access;
using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Measurements.Workload;

// The write trace of the reference fixture (docs/design/milestone-1-engine-contract.md, "Reproducible
// first fixture"). One cycle is 40 single-root User partial assignments, 8 single-root Setting saves and
// one two-root User/Group write batch: 50 logical root changes in 49 calls. Four cycles a second make the
// ordinary profile of 200 changes a second.
//
// Each kind of change walks its own entities in the order of their identities, so that a cycle never
// touches one root twice and its calls can be issued by concurrent callers in any order:
// - the assignments set DisplayName of 40 consecutive users, the walk passing every user in 2,500
//   cycles;
// - the saves write 8 consecutive settings whole, with Value changed, every setting in 1,250 cycles;
// - the batch sets IsActive of one user and Name of one group, the users from the last identity down,
//   the groups from the first up.
// Values alternate by pass: a walk's first pass writes a value other than the fixture's, of the same
// length in UTF-8, the next pass the fixture's value again, and so on, so that every change a cycle makes
// changes what the entity held before, when the trace runs from the fixture's state and in the order of
// its cycles.
internal sealed class WriteTrace
{
    public const int UserAssignments = 40;

    public const int SettingSaves = 8;

    public const int CallsPerCycle = UserAssignments + SettingSaves + 1;

    public const int ChangesPerCycle = UserAssignments + SettingSaves + 2;

    public const int CyclesPerSecond = 4;

    // The trace of the fixture whose records are given, for a schema of its full form. It keeps the
    // settings, which a save writes whole, and nothing else of the records.
    public WriteTrace(LatticeSchema schema, IEnumerable<LatticeRecord> fixture) =>
        throw new NotSupportedException("The write trace is not built yet.");

    // The calls of the cycle of the number given, from 0, in the order the cycle lists them; the same
    // calls for the same number on every run.
    public IReadOnlyList<WriteCall> Cycle(long cycle) =>
        throw new NotSupportedException("The write trace is not built yet.");
}
