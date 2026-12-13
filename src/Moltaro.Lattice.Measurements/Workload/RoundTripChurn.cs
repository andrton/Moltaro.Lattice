using System.Globalization;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Measurements.Fixture;
using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Measurements.Workload;

// The churn trace of the memory gate: bounded and deterministic, it changes every root of the reference
// fixture and ends at a logical state equal to the loaded fixture, so that a footprint taken after load
// and one taken after the churn compare directly and what the churn leaves retained shows as growth.
// Every side of the comparison applies the same changes, each as a single-root write.
//
// It runs in four passes over the fixture, in the order of its records:
// 1. Away: every root is saved in its moved form (Moved). A Dictionary value moves to another value of
//    its set (Region and Section to the next of their 16, each permission of a role 8 places on among
//    the 64); the indexed text moves to a value no root of the fixture holds, so that a Unique index
//    never sees two equal values (Login, Email, Name of a group, of a role and of a setting, each with a
//    mark appended); DisplayName grows, IsActive flips, the references and the options move to their
//    neighbours, Value changes the case of its ASCII letters and keeps its length.
// 2. Delete: every root whose identity, or for a setting the number of its key, is a multiple of
//    DeletedEvery is deleted: a fixed share of 10% of every type.
// 3. Recreate: the deleted roots are inserted again with the fixture's values.
// 4. Back: every root that was not deleted is saved with its fixture record.
// Away gives the first pass, Return the other three, Changes all four in order.
internal static class RoundTripChurn
{
    // Every root whose number is a multiple of this is deleted and recreated.
    public const int DeletedEvery = 10;

    // What the moved form appends to an indexed text, which no text of the fixture ends with.
    private const string MovedMark = "~moved";

    // How many places a permission of a role moves among the 64.
    private const int PermissionShift = 8;

    // The changes of the whole trace for the fixture whose records are given, for a schema of its full
    // form: Away, then Return. The records are enumerated once for each pass, so a sequence that
    // ReferenceFixture.Generate returns is generated again for each and no copy of the fixture is kept.
    public static IEnumerable<RootChange> Changes(LatticeSchema schema, IEnumerable<LatticeRecord> fixture) =>
        Away(schema, fixture).Concat(Return(schema, fixture));

    // The first pass: a Save of the moved form of every root.
    public static IEnumerable<RootChange> Away(LatticeSchema schema, IEnumerable<LatticeRecord> fixture)
    {
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(fixture);

        return fixture.Select(record => Write(RootChangeKindEnum.Save, Moved(record)));
    }

    // The other three passes, from the state Away leaves: Delete, Recreate and Back.
    public static IEnumerable<RootChange> Return(LatticeSchema schema, IEnumerable<LatticeRecord> fixture)
    {
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(fixture);

        return Deletes(fixture)
            .Concat(fixture.Where(Deleted).Select(record => Write(RootChangeKindEnum.Insert, record)))
            .Concat(fixture.Where(record => !Deleted(record)).Select(record => Write(RootChangeKindEnum.Save, record)));
    }

    // The moved form of a record of the fixture, as Away saves it: a new record with the same key.
    public static LatticeRecord Moved(LatticeRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);

        var moved = RecordCopies.Copy(record);

        switch (record.EntityType.Name)
        {
            case "User":
                moved["Login"] = (string)record["Login"]! + MovedMark;
                moved["Email"] = (string)record["Email"]! + MovedMark;
                moved["DisplayName"] = (string)record["DisplayName"]! + " moved";
                moved["Region"] = NextOfSixteen((string)record["Region"]!);
                moved["IsActive"] = !(bool)record["IsActive"]!;
                moved["Groups"] = Neighbours((IEnumerable<long>)record["Groups"]!, FixtureRecords.Groups);
                break;
            case "Group":
                moved["Name"] = (string)record["Name"]! + MovedMark;
                moved["Roles"] = Neighbours((IEnumerable<long>)record["Roles"]!, FixtureRecords.Roles);
                break;
            case "Role":
                moved["Name"] = (string)record["Name"]! + MovedMark;
                moved["Permissions"] = ((IEnumerable<string>)record["Permissions"]!).Select(MovedPermission).ToList();
                break;
            case "Setting":
                moved["Section"] = NextOfSixteen((string)record["Section"]!);
                moved["Name"] = (string)record["Name"]! + MovedMark;
                moved["Value"] = WriteTrace.SwapCase((string)record["Value"]!);
                moved["Options"] = ((IEnumerable<KeyValuePair<string, string>>)record["Options"]!)
                    .ToDictionary(option => NextOfSixteen(option.Key), option => NextOfSixteen(option.Value), StringComparer.Ordinal);
                break;
            default:
                throw new ArgumentException($"The entity type {record.EntityType.Name} is no type of the reference fixture.", nameof(record));
        }

        return moved;
    }

    private static IEnumerable<RootChange> Deletes(IEnumerable<LatticeRecord> fixture) =>
        fixture.Where(Deleted).Select(record =>
            new RootChange(RootChangeKindEnum.Delete, record.EntityType.Name, record[record.EntityType.PrimaryKey[0].Name]!, null, null, null));

    private static bool Deleted(LatticeRecord record) => RecordCopies.Number(record) % DeletedEvery == 0;

    private static RootChange Write(RootChangeKindEnum kind, LatticeRecord record) =>
        new(kind, record.EntityType.Name, record[record.EntityType.PrimaryKey[0].Name]!, null, null, record);

    // The next value of a set of 16 values numbered from 01 at the end, the last followed by the first:
    // region-16 by region-01.
    private static string NextOfSixteen(string value)
    {
        var number = int.Parse(value.AsSpan(value.Length - 2), provider: null);

        return string.Concat(value.AsSpan(0, value.Length - 2), (number % 16 + 1).ToString("D2", CultureInfo.InvariantCulture));
    }

    private static string MovedPermission(string permission)
    {
        var number = int.Parse(permission.AsSpan(permission.Length - 2), provider: null);

        return string.Concat(permission.AsSpan(0, permission.Length - 2), ((number - 1 + PermissionShift) % 64 + 1).ToString("D2", CultureInfo.InvariantCulture));
    }

    // Each reference moved to the next identity of its target type, the last to the first.
    private static List<long> Neighbours(IEnumerable<long> references, int targets) =>
        [.. references.Select(reference => reference % targets + 1)];
}
