using Moltaro.Lattice.Measurements.Fixture;

namespace Moltaro.Lattice.Measurements.Workload;

// The read mix of the reference fixture (docs/design/milestone-1-engine-contract.md, "Reproducible first
// fixture"), as a deterministic sequence from a seed: 80% reads by identifier, of which a fixed 5% name a
// missing key, 15% exact lookups of a declared index and 5% leading-key or range lookups with Limit 20;
// within every class 80% of the reads address User, 10% Setting, 5% Group and 5% Role. The 5% of missing
// keys are 5% of the reads by identifier, which is how the fixture's text reads, so 4% of all reads.
//
// The proportions are exact in every block of BlockLength reads, so that a run of any whole number of
// blocks has them exactly and a short sample has them nearly: a block holds 1,600 reads by identifier,
// 80 of them of a missing key, 300 exact lookups and 100 range lookups, each class split by the type mix,
// in an order the seed shuffles. The keys and values are drawn from the seed within the fixture's own
// value sets, so a key that is not missing names an entity of the fixture. An exact lookup is sure to
// find at least one only at the fixture state: once writes have changed the values it draws from, it may
// find none.
//
// The indexes each class uses:
// - Identifier: the primary key of every type; a missing key is an identity past the last of its type,
//   or for a setting a key of the same format past the last one.
// - ExactIndex: User ByLogin and ByEmail, half each; Group ByName; Role ByName; Setting
//   BySectionAndName with both fields.
// - Range: User ByRegionAndLogin by Region from a Login; Setting BySectionAndName by Section; Group
//   ByName and Role ByName from a Name.
//
// Every read goes through a record by name (ILatticeSet by the name of its entity type), not through an
// entity class: both are equal ways to the same data, and a record needs no class for any of the four
// types. A small read returns owned values: a record, or a list of records. The reads through protected
// views are not part of the mix; Views gives their stream.
internal static class ReadMix
{
    // The reads of one block, in which every proportion of the mix is exact.
    public const int BlockLength = 2_000;

    // The reads by identifier of one block, the missing keys among them, the exact lookups and the range
    // lookups.
    public const int IdentifierReads = 1_600;

    public const int MissingReads = 80;

    public const int ExactReads = 300;

    public const int RangeReads = 100;

    // The Limit of a range read.
    public const int RangeLimit = 20;

    // The stream of views draws from a generator of its own, so that it never repeats the draws of the
    // mix of the same seed.
    private const ulong ViewStream = 0x5649_4557_5300_0000UL;

    // The type mix within a class, in percent; the shares of one class add up to 100.
    private static readonly (string EntityType, int Percent)[] TypeMix = [("User", 80), ("Setting", 10), ("Group", 5), ("Role", 5)];

    // The read mix from the seed: an endless sequence, block after block; the same sequence for the same
    // seed on every run.
    public static IEnumerable<ReadRequest> Generate(ulong seed)
    {
        var values = FixtureIndexValues.Of;
        var random = new FixtureRandom(seed);
        var slots = Slots();

        while (true)
        {
            Shuffle(slots, random);

            foreach (var (readClass, entityType, missing, index) in slots)
            {
                yield return readClass switch
                {
                    ReadClassEnum.Identifier => Identifier(entityType, missing, random),
                    ReadClassEnum.ExactIndex => Exact(entityType, index, values, random),
                    _ => Range(entityType, values, random),
                };
            }
        }
    }

    // The stream of reads through protected views from the seed: an endless sequence of reads of users
    // by an identifier that exists, each viewing the Login, the Region and the first of the Groups; the
    // same sequence for the same seed on every run.
    public static IEnumerable<ReadRequest> Views(ulong seed)
    {
        var random = new FixtureRandom(seed ^ ViewStream);

        while (true)
        {
            yield return new ReadRequest(ReadClassEnum.View, "User", (long)random.Below(FixtureRecords.Users) + 1, null, null, null, null, false);
        }
    }

    // The reads of one block before the shuffle: each class split by the type mix, the missing keys
    // among the reads by identifier of each type, and the exact lookups of users split between their two
    // indexes.
    private static List<(ReadClassEnum Class, string EntityType, bool Missing, string? Index)> Slots()
    {
        var slots = new List<(ReadClassEnum, string, bool, string?)>(BlockLength);

        foreach (var (entityType, percent) in TypeMix)
        {
            var identifiers = IdentifierReads * percent / 100;
            var missing = MissingReads * percent / 100;
            var exact = ExactReads * percent / 100;
            var ranges = RangeReads * percent / 100;

            for (var read = 0; read < identifiers; read++)
            {
                slots.Add((ReadClassEnum.Identifier, entityType, read < missing, null));
            }

            for (var read = 0; read < exact; read++)
            {
                var index = entityType switch
                {
                    "User" => read % 2 == 0 ? "ByLogin" : "ByEmail",
                    "Setting" => "BySectionAndName",
                    _ => "ByName",
                };

                slots.Add((ReadClassEnum.ExactIndex, entityType, false, index));
            }

            for (var read = 0; read < ranges; read++)
            {
                slots.Add((ReadClassEnum.Range, entityType, false, null));
            }
        }

        return slots;
    }

    // Fisher-Yates, from the generator of the mix.
    private static void Shuffle<T>(List<T> items, FixtureRandom random)
    {
        for (var last = items.Count - 1; last > 0; last--)
        {
            var other = random.Below(last + 1);
            (items[last], items[other]) = (items[other], items[last]);
        }
    }

    private static ReadRequest Identifier(string entityType, bool missing, FixtureRandom random)
    {
        var count = Count(entityType);

        // A missing key is past the last identity of its type, within as many identities again.
        var number = (long)random.Below(count) + 1 + (missing ? count : 0);
        object key = entityType == "Setting" ? FixtureIndexValues.SettingKey(number) : number;

        return new ReadRequest(ReadClassEnum.Identifier, entityType, key, null, null, null, null, missing);
    }

    private static ReadRequest Exact(string entityType, string? index, FixtureIndexValues values, FixtureRandom random)
    {
        long number = random.Below(Count(entityType)) + 1;

        var (first, second) = (entityType, index) switch
        {
            ("User", "ByLogin") => (FixtureIndexValues.Login(number), null),
            ("User", _) => (FixtureIndexValues.Email(number), null),
            ("Group", _) => (FixtureIndexValues.GroupName(number), null),
            ("Role", _) => (FixtureIndexValues.RoleName(number), (string?)null),
            _ => (values.Section(number), FixtureIndexValues.SettingName(number)),
        };

        return new ReadRequest(ReadClassEnum.ExactIndex, entityType, null, index, first, second, null, false);
    }

    private static ReadRequest Range(string entityType, FixtureIndexValues values, FixtureRandom random)
    {
        long number = random.Below(Count(entityType)) + 1;

        return entityType switch
        {
            "User" => new ReadRequest(ReadClassEnum.Range, entityType, null, "ByRegionAndLogin", values.Region(number), null, FixtureIndexValues.Login(number), false),
            "Setting" => new ReadRequest(ReadClassEnum.Range, entityType, null, "BySectionAndName", values.Section(number), null, null, false),
            "Group" => new ReadRequest(ReadClassEnum.Range, entityType, null, "ByName", null, null, FixtureIndexValues.GroupName(number), false),
            _ => new ReadRequest(ReadClassEnum.Range, entityType, null, "ByName", null, null, FixtureIndexValues.RoleName(number), false),
        };
    }

    private static int Count(string entityType) => entityType switch
    {
        "User" => FixtureRecords.Users,
        "Group" => FixtureRecords.Groups,
        "Role" => FixtureRecords.Roles,
        _ => FixtureRecords.Settings,
    };
}
