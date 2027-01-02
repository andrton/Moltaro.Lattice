using Moltaro.Lattice.Engine.Tests.Engine.Replication.Reloading;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.TestSupport.Indexes.EveryType;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.CollectionMembers.Search.Writers.Probes;

// The schema of MembersUnderEveryWriterProbes: the entities whose members move, beside what the nodes of a reload need
// (ReloadSchema), and the values to choose from. Half of the texts are longer than an entry of an index holds itself.
internal static class MovingSchema
{
    public const string EntityType = "Moving";

    public const int Steady = 60;

    // Those with the ids after them are inserted and deleted by turns.
    public const int Flickering = 180;

    public const int WriterCount = 3;

    // The tags and the codes that move, in two spellings that the index holds equal.
    public static readonly string[] Tags = [.. Enumerable.Range(0, 45).Select(tag => $"tag é{tag:D2}".PadRight(tag % 2 == 0 ? 8 : 90 + tag, 'x'))];

    public static readonly string[] OtherTags = [.. Tags.Select(tag => tag.ToUpperInvariant())];

    // Each text is made once: the model keeps the uppercase form of every text it has compared.
    private static readonly string[] KeptTags = [.. Enumerable.Range(0, Steady + Flickering + 1).Select(id => $"kept {id:D3}".PadRight(id % 3 == 0 ? 80 : 9, 'k'))];

    private static readonly string[] OtherKeptTags = [.. KeptTags.Select(tag => tag.ToUpperInvariant())];

    private static readonly string[] Tokens = [.. Enumerable.Range(0, WriterCount + 1).Select(writer => $"token {writer}".PadRight(70, 't'))];

    private static readonly EveryField Text = EveryField.All.Single(field => field.Name == "Folded") with
    {
        Nullable = false,
        Pool = [.. Tags, .. Enumerable.Range(1, WriterCount).Select(TokenOf), .. Enumerable.Range(1, Steady).Select(id => KeptBy(id, 0))],
    };

    private static readonly EveryField Code = EveryField.All.Single(field => field.Name == "Int64") with { Nullable = false, Pool = [0L, 1L, 2L, 3L, 60L, 61L, 62L, 101L, 102L, 103L] };

    private static readonly EveryField Number = EveryField.All.Single(field => field.Name == "Count") with { Pool = [0, 1, 2, 3, 4, 50, 500] };

    public static IReadOnlyList<MovingIndex> Indexes { get; } =
    [
        Of(0, "ByTag", [Tag("""[4, "Element"]""")], entity => entity.Tags.Select(tag => new object?[] { tag })),
        Of(1, "ByCode", [Code with { Path = """[5, "Element"]""" }], entity => entity.Codes.Select(code => new object?[] { code })),
        Of(2, "ByPlace", [Tag("""[6, "Key"]"""), Number with { Path = """[6, "Value"]""" }], entity => entity.Places.Select(place => new object?[] { place.Tag, place.Number })),
        Of(3, "ByVersion", [Number with { Path = "2" }], entity => [[entity.Version]]),
        Of(4, "ByKindAndTag", [Number with { Path = "3" }, Tag("""[4, "Element"]""")], entity => entity.Tags.Select(tag => new object?[] { entity.Kind, tag })),
        Of(5, "ByCodeAndVersion", [Code with { Path = """[5, "Element"]""" }, Number with { Path = "2" }], entity => entity.Codes.Select(code => new object?[] { code, entity.Version })),
    ];

    public static LatticeSchema Schema { get; } = ReloadSchema.With($$"""
        {
          "Id": 3, "Name": "{{EntityType}}",
          "Fields": [
            { "Id": 1, "Name": "Id", "Type": "Int64" },
            { "Id": 2, "Name": "Version", "Type": "Int32" },
            { "Id": 3, "Name": "Kind", "Type": "Int32" },
            { "Id": 4, "Name": "Tags", "Type": "List", "Element": { "Type": "String", "Comparison": "OrdinalIgnoreCase" } },
            { "Id": 5, "Name": "Codes", "Type": "Set", "Element": { "Type": "Int64" } },
            { "Id": 6, "Name": "Places", "Type": "Map", "Key": { "Type": "String", "Comparison": "OrdinalIgnoreCase" }, "Value": { "Type": "Int32" } }
          ],
          "PrimaryKey": [1],
          "Indexes": [ {{string.Join(", ", Indexes.Select(index => EverySchema.Declared(index.Index, index.Place)))}} ]
        },
        {
          "Id": 4, "Name": "{{Ballast.EntityType}}",
          "Fields": [ { "Id": 1, "Name": "Id", "Type": "Int64" }, { "Id": 2, "Name": "Data", "Type": "Binary" } ],
          "PrimaryKey": [1]
        }
        """);

    // What an entity keeps through its versions, in one of two spellings; every third one is long.
    public static string KeptBy(long id, int spelling) => (spelling % 2 == 0 ? KeptTags : OtherKeptTags)[id];

    // What one batch after the other moves between two entities of one writer.
    public static string TokenOf(int writer) => Tokens[writer];

    public static long CodeOfToken(int writer) => 100 + writer;

    private static EveryField Tag(string path) => Text with { Path = path };

    private static MovingIndex Of(int place, string name, IReadOnlyList<EveryField> fields, Func<MovingEntity, IEnumerable<object?[]>> keysOf) =>
        new(place, new EveryIndex(name, fields, Unique: false), keysOf);
}
