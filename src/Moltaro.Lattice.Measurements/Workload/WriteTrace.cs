using System.Collections;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Measurements.Fixture;
using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Measurements.Workload;

// The write trace of the reference fixture (docs/design/milestone-1-engine-contract.md, "Reproducible
// first fixture"). One cycle is 40 single-root User partial assignments, 8 single-root Setting saves and
// one two-root User/Group write batch: 50 logical root changes in 49 calls. How many cycles a second are
// offered is the manifest's to say; four make the ordinary profile of 200 changes a second.
//
// Each kind of change walks its own entities in the order of their identities, so that a cycle never
// touches one root twice and its calls can be issued by concurrent callers in any order:
// - the assignments set DisplayName of 40 consecutive users, cycle c the users 40c + 1 to 40c + 40,
//   the walk passing every user in 2,500 cycles;
// - the saves write 8 consecutive settings whole, with Value changed, every setting in 1,250 cycles;
// - the batch sets IsActive of the user that the walk of the assignments reaches half a pass later, the
//   user 40c + 50,001, so that it is never among the users the cycle assigns, and Name of one group, the
//   groups walked from the first up, every group in 10,000 cycles.
// Identities wrap from the last of their type to the first. Values alternate by pass: a walk's first
// pass writes a value other than the fixture's, of the same length in UTF-8, the next pass the fixture's
// value again, and so on, so that every change a cycle makes changes what the entity held before, when
// the trace runs from the fixture's state and in the order of its cycles.
internal sealed class WriteTrace
{
    public const int UserAssignments = 40;

    public const int SettingSaves = 8;

    public const int CallsPerCycle = UserAssignments + SettingSaves + 1;

    public const int ChangesPerCycle = UserAssignments + SettingSaves + 2;

    // Where the walk of the batch users starts: half a pass of the users ahead of the assignments.
    private const long BatchUserOffset = FixtureRecords.Users / 2;

    // The settings of the fixture by identity from 1 at position 0, which a save writes whole, and the
    // IsActive of every user, which the batch flips.
    private readonly LatticeRecord[] _settings = new LatticeRecord[FixtureRecords.Settings];

    private readonly BitArray _active = new(FixtureRecords.Users);

    // The trace of the fixture whose records are given, for a schema of its full form. It keeps the
    // settings, which a save writes whole, and the IsActive of every user, which the batch flips, and
    // nothing else of the records.
    public WriteTrace(LatticeSchema schema, IEnumerable<LatticeRecord> fixture)
    {
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(fixture);

        foreach (var record in fixture)
        {
            switch (record.EntityType.Name)
            {
                case "User":
                    _active[(int)RecordCopies.Number(record) - 1] = (bool)record["IsActive"]!;
                    break;
                case "Setting":
                    _settings[RecordCopies.Number(record) - 1] = record;
                    break;
            }
        }
    }

    // The calls of the cycle of the number given, from 0, in the order the cycle lists them; the same
    // calls for the same number on every run.
    public IReadOnlyList<WriteCall> Cycle(long cycle)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(cycle);

        var calls = new List<WriteCall>(CallsPerCycle);

        for (var step = 0; step < UserAssignments; step++)
        {
            var (user, away) = Walk(UserAssignments * cycle + step, 0, FixtureRecords.Users);
            var name = FormattableString.Invariant($"{(away ? "user" : "User")} {user:D8}");

            calls.Add(new WriteCall(WriteCallKindEnum.UserAssignment, [Assign("User", user, "DisplayName", name)]));
        }

        for (var step = 0; step < SettingSaves; step++)
        {
            var (setting, away) = Walk(SettingSaves * cycle + step, 0, FixtureRecords.Settings);
            var record = _settings[setting - 1];

            if (away)
            {
                record = RecordCopies.Copy(record);
                record["Value"] = SwapCase((string)record["Value"]!);
            }

            calls.Add(new WriteCall(WriteCallKindEnum.SettingSave, [new RootChange(RootChangeKindEnum.Save, "Setting", record["Key"]!, null, null, record)]));
        }

        var (batchUser, userAway) = Walk(UserAssignments * cycle, BatchUserOffset, FixtureRecords.Users);
        var (group, groupAway) = Walk(cycle, 0, FixtureRecords.Groups);
        var active = _active[(int)batchUser - 1];
        var groupName = FormattableString.Invariant($"{(groupAway ? "GROUP" : "group")}-{group:D5}");

        calls.Add(new WriteCall(WriteCallKindEnum.UserGroupBatch,
        [
            Assign("User", batchUser, "IsActive", userAway ? !active : active),
            Assign("Group", group, "Name", groupName),
        ]));

        return calls;
    }

    // The ASCII letters of a text with their case changed and every other character kept: the same length
    // in UTF-8, and another text whenever it holds a letter, as every Value of the fixture does.
    public static string SwapCase(string text) => string.Create(text.Length, text, static (characters, source) =>
    {
        for (var position = 0; position < source.Length; position++)
        {
            var character = source[position];

            characters[position] = char.IsAsciiLetterUpper(character) ? char.ToLowerInvariant(character)
                : char.IsAsciiLetterLower(character) ? char.ToUpperInvariant(character)
                : character;
        }
    });

    // The identity a walk over count entities that starts at the offset reaches at the position given,
    // and whether it writes the value other than the fixture's there: on its first pass over that entity,
    // its third, and so on. A walk passes every entity once in each count of positions from its start.
    private static (long Identity, bool Away) Walk(long position, long offset, int count) =>
        ((offset + position) % count + 1, position / count % 2 == 0);

    private static RootChange Assign(string entityType, long key, string field, object value) =>
        new(RootChangeKindEnum.Assign, entityType, key, field, value, null);
}
