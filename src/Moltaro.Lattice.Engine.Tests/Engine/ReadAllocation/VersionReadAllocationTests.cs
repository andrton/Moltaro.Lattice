using Moltaro.Lattice.Access;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.TestSupport;
using static Moltaro.Lattice.Engine.Tests.ManagedAllocation;

namespace Moltaro.Lattice.Engine.Tests.Engine.ReadAllocation;

// A version filled on every read costs a read by key only what the filled value is: an Int64 version
// costs a class nothing and a record the box of its value; a String version costs the text of the
// revision. Otherwise the read allocates the returned copy and nothing else, as ReadAllocationTests
// states for an entity type without a version. Each read is measured alone, after the same read.
[Collection<ManagedAllocationCollection>]
public sealed class VersionReadAllocationTests
{
    private static readonly LatticeSchema Schema = LatticeSchema.Compile($$"""
        {
          "EntityTypes": [
            {
              "Id": 1, "Name": "Counted", "ClrType": "{{typeof(Counted).FullName}}", "Version": "Version",
              "Fields": [ { "Id": 1, "Name": "Id", "Type": "Int64" }, { "Id": 2, "Name": "Text", "Type": "String" }, { "Id": 3, "Name": "Version", "Type": "Int64" } ],
              "PrimaryKey": [1]
            },
            {
              "Id": 2, "Name": "Stamped", "ClrType": "{{typeof(Stamped).FullName}}", "Version": "Stamp",
              "Fields": [ { "Id": 1, "Name": "Id", "Type": "Int64" }, { "Id": 2, "Name": "Text", "Type": "String" }, { "Id": 3, "Name": "Stamp", "Type": "String", "Nullable": true } ],
              "PrimaryKey": [1]
            }
          ]
        }
        """);

    [Theory(Skip = NotBuiltYet.Reason)]
    [InlineData(10)]
    [InlineData(30_000)]
    public async Task Read_by_key_through_a_class_allocates_the_returned_object_its_text_and_the_text_of_a_String_version(int characters)
    {
        await using var database = await EngineMaster.OpenAsync(Schema);
        var counted = database.Set<Counted>();
        var stamped = database.Set<Stamped>();
        var text = new string('t', characters);
        await counted.InsertAsync(new Counted { Id = 1, Text = text });
        await stamped.InsertAsync(new Stamped { Id = 1, Text = text });
        var textBytes = Measure(() => new string(' ', characters));
        var revisionText = Measure(() => new string(' ', 32));

        var (readCounted, countedBytes) = Measured(() => counted.Get(1L));
        var (readStamped, stampedBytes) = Measured(() => stamped.Get(1L));

        Assert.NotEqual(0, readCounted!.Version);
        Assert.Equal(32, readStamped!.Stamp!.Length);
        Assert.Equal(Measure(() => new Counted()) + textBytes, countedBytes);
        Assert.Equal(Measure(() => new Stamped()) + textBytes + revisionText, stampedBytes);
    }

    [Theory(Skip = NotBuiltYet.Reason)]
    [InlineData(10)]
    [InlineData(30_000)]
    public async Task Read_by_key_by_name_allocates_the_returned_record_what_it_holds_and_the_filled_version(int characters)
    {
        await using var database = await EngineMaster.OpenAsync(Schema);
        var counted = database.Set("Counted");
        var stamped = database.Set("Stamped");
        var text = new string('t', characters);
        await counted.InsertAsync(new LatticeRecord(counted.EntityType) { ["Id"] = 1L, ["Text"] = text });
        await stamped.InsertAsync(new LatticeRecord(stamped.EntityType) { ["Id"] = 1L, ["Text"] = text });
        var id = 1L;
        var version = 2L;
        var boxedKey = Measure(() => id);
        var boxedVersion = Measure(() => version);
        var textBytes = Measure(() => new string(' ', characters));
        var revisionText = Measure(() => new string(' ', 32));

        var (readCounted, countedBytes) = Measured(() => counted.Get(1L));
        var (readStamped, stampedBytes) = Measured(() => stamped.Get(1L));

        Assert.NotEqual(0L, readCounted!["Version"]);
        Assert.Equal(32, ((string)readStamped!["Stamp"]!).Length);
        Assert.Equal(Measure(() => new LatticeRecord(counted.EntityType)) + boxedKey + textBytes + boxedVersion, countedBytes);
        Assert.Equal(Measure(() => new LatticeRecord(stamped.EntityType)) + boxedKey + textBytes + revisionText, stampedBytes);
    }

    // What a read returns and allocates, measured after the same read ran once.
    private static (T? Read, long Allocated) Measured<T>(Func<T?> read)
        where T : class
    {
        _ = read();

        var start = GC.GetAllocatedBytesForCurrentThread();
        var result = read();

        return (result, GC.GetAllocatedBytesForCurrentThread() - start);
    }

    private sealed class Counted
    {
        public long Id { get; set; }

        public string Text { get; set; } = "";

        public long Version { get; set; }
    }

    private sealed class Stamped
    {
        public long Id { get; set; }

        public string Text { get; set; } = "";

        public string? Stamp { get; set; }
    }
}
