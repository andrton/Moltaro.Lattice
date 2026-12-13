using Moltaro.Lattice.Access;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.Storage.Roots;

namespace Moltaro.Lattice.Engine.Tests.Storage.Values.Layouts;

public sealed class CompositeLayoutTests
{
    [Theory(Skip = TestSupport.CompositeKeys.Pending)]
    [InlineData("Int64", 16, 0)]
    [InlineData("String", 24, 1)]
    public void Identity_fields_are_stored_once_and_a_reference_uses_the_same_width_plus_one_bit_if_optional(
        string second, int width, int descriptors)
    {
        var schema = Schema(["Int64", second], nullable: true);
        var target = RootLayout.Compile(schema.EntityTypes[0], schema);
        var source = RootLayout.Compile(schema.EntityTypes[1], schema);
        Assert.Equal(32 + width, target.FixedSize);
        Assert.Equal(32 + 1 + 1 + width, source.FixedSize);
        Assert.Equal(1, source.NullableCount);
        Assert.Equal(descriptors, source.DescriptorCount);
        Assert.Equal(2u, source.LayoutVersion);
    }

    [Theory(Skip = TestSupport.CompositeKeys.Pending)]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(1)]
    public async Task The_root_header_and_every_reference_part_must_fit_one_block(int extra)
    {
        // 32 bytes of header, a UInt8 identity and one required reference.
        var schema = Schema(FixedWidths(65_536 - 32 - 1 + extra));
        await ExpectOpenAsync(schema, extra);
        if (extra <= 0)
        {
            Assert.Equal(65_536 + extra, RootLayout.Compile(schema.EntityTypes[1], schema).FixedSize);
        }
    }

    [Theory(Skip = TestSupport.CompositeKeys.Pending)]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(1)]
    public async Task A_collection_reserves_inline_room_for_every_text_part_of_an_element(int extra)
    {
        // Both target strings use dictionary storage. Each reference part still
        // needs a 16-byte descriptor and 64 bytes of room for inline text.
        var schema = Schema(["String", "String", .. FixedWidths(65_504 - 2 * (16 + 64) + extra)], list: true);
        await ExpectOpenAsync(schema, extra);
        if (extra <= 0)
        {
            var source = schema.EntityTypes[1];
            var layout = RootLayout.Compile(source, schema);
            var element = layout.Structure.ElementOf(layout.Structure.PositionOf([source.GetField("Link")]));
            Assert.Equal(2, element.DescriptorCount);
            Assert.Equal(65_504 - 128 + extra, element.Size);
            Assert.Equal(1, element.RecordsPerChunk);
        }
    }

    [Theory(Skip = TestSupport.CompositeKeys.Pending)]
    [InlineData(false, -1)]
    [InlineData(false, 0)]
    [InlineData(false, 1)]
    [InlineData(true, -1)]
    [InlineData(true, 0)]
    [InlineData(true, 1)]
    public async Task An_index_counts_all_reference_parts_and_one_null_marker_for_the_whole_field(bool text, int extra)
    {
        // 8 bytes of locator and one byte for the sole nullable field.
        var available = (text ? 16_362 : 16_364) - 8 - 1 + extra;
        string[] fields = text ? ["String", "String", .. FixedWidths(available - 2 * 65)] : FixedWidths(available);
        var schema = Schema(fields, nullable: true, indexed: true);
        await ExpectOpenAsync(schema, extra);
        if (extra == 0)
        {
            await using var database = await LatticeDatabase.OpenAsync(new LatticeDatabaseOptions
            {
                Schema = schema,
                PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            });
            var sources = database.Set("Source");
            var parts = fields.Select(type => type switch
            {
                "String" => (LatticeKeyPart)new string('x', 64),
                "Guid" => Guid.Empty,
                _ => (byte)0,
            }).ToArray();
            var value = PrimaryKey.Create(parts);
            await sources.InsertAsync(new LatticeRecord(sources.EntityType) { ["Id"] = 1, ["Link"] = value });
            var index = sources.Index("ByLink");
            Assert.Equal((byte)1, Assert.Single(index.Find(IndexKey.Equal(value)))["Id"]);
            parts[^1] = (byte)1;
            Assert.Empty(index.Find(IndexKey.Equal(PrimaryKey.Create(parts))));
        }
    }

    private static async Task ExpectOpenAsync(LatticeSchema schema, int extra)
    {
        await using var database = LatticeDatabase.Create(new LatticeDatabaseOptions
        {
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            Schema = schema,
        });
        if (extra > 0)
        {
            var error = await Assert.ThrowsAsync<LatticeException>(() => database.OpenAsync().AsTask());
            Assert.Equal(LatticeErrorEnum.InvalidSchema, error.Error);
            return;
        }

        await database.OpenAsync();
        Assert.Equal(LatticeDatabaseStateEnum.Ready, database.State);
    }

    private static string[] FixedWidths(int bytes) =>
        [.. Enumerable.Repeat("Guid", bytes / 16), .. Enumerable.Repeat("UInt8", bytes % 16)];

    private static LatticeSchema Schema(string[] types, bool nullable = false, bool list = false, bool indexed = false)
    {
        var fields = types.Select((type, i) =>
        {
            var storage = type == "String" ? """, "StringStorage": "Dictionary" """ : "";
            return $$"""{ "Id": {{i + 1}}, "Name": "Part{{i}}", "Type": "{{type}}"{{storage}} }""";
        });
        var ids = Enumerable.Range(1, types.Length);
        var reference = $$""" "Type": "Reference", "EntityType": "Target", "Nullable": {{(nullable ? "true" : "false")}} """;
        var declaration = list ? $$""" "Type": "List", "Element": { {{reference}} } """ : reference;
        var indexes = indexed ? """[ { "Id": 1, "Name": "ByLink", "Fields": [2] } ]""" : "[]";
        return LatticeSchema.Compile($$"""
            {
              "EntityTypes": [
                { "Id": 1, "Name": "Target", "Fields": [{{string.Join(",", fields)}}], "PrimaryKey": [{{string.Join(",", ids)}}] },
                { "Id": 2, "Name": "Source",
                  "Fields": [ { "Id": 1, "Name": "Id", "Type": "UInt8" }, { "Id": 2, "Name": "Link", {{declaration}} } ],
                  "PrimaryKey": [1], "Indexes": {{indexes}} }
              ]
            }
            """);
    }
}
