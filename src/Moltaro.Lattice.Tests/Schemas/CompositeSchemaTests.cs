namespace Moltaro.Lattice.Tests.Schemas;

public sealed class CompositeSchemaTests
{
    private static readonly string[] Catalog = ["Int8", "UInt8", "Int16", "UInt16", "Int32", "UInt32", "Int64", "UInt64", "Guid", "String"];

    [Theory(Skip = TestSupport.CompositeKeys.Pending)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(10)]
    public void The_saved_key_preserves_field_identity_and_order_for_every_key_type(int count)
    {
        for (var start = 0; start < Catalog.Length; start++)
        {
            var fields = Catalog.Select((type, i) => new { Id = i + 1, Name = $"Part{i}", Type = type }).ToArray();
            int[] ids = [.. Enumerable.Range(0, count).Select(i => (start + 3 * i) % fields.Length + 1)];
            var descriptor = new { EntityTypes = new[] { new { Id = 1, Name = "Item", Fields = fields, PrimaryKey = ids } } };
            var schema = LatticeSchema.Compile(System.Text.Json.JsonSerializer.Serialize(descriptor));
            using var stream = new MemoryStream();
            schema.Save(stream);
            stream.Position = 0;
            var loaded = LatticeSchema.Load(stream);
            Assert.Equal(schema.Fingerprint, loaded.Fingerprint);
            Assert.Equal(schema.EntityTypes[0].LayoutFingerprint, loaded.EntityTypes[0].LayoutFingerprint);
            foreach (var type in new[] { schema.EntityTypes[0], loaded.EntityTypes[0] })
            {
                Assert.Equal(ids, type.PrimaryKey.Select(field => field.Id));
                foreach (var part in type.PrimaryKey)
                {
                    Assert.Same(type.Fields[part.Id - 1], part);
                    Assert.Equal(Catalog[part.Id - 1], part.Declaration.Type.ToString());
                }

                if (type.PrimaryKey is IList<LatticeField> writable)
                {
                    Assert.Throws<NotSupportedException>(() => writable[0] = type.Fields[^1]);
                }
            }
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("1,1")]
    [InlineData("1,7")]
    [InlineData("7,1")]
    [InlineData("1,2", "String", true)]
    [InlineData("2,1", "Int16", true)]
    [InlineData("1,2", "Decimal")]
    [InlineData("1,2", "Binary")]
    [InlineData("2,1", "Boolean")]
    [InlineData("1,2", "Float32")]
    [InlineData("1,2", "DateOnly")]
    public void The_key_requires_distinct_known_required_key_fields(string? ids, string type = "String", bool nullable = false)
    {
        var key = ids is null ? "" : $""", "PrimaryKey": [{ids}]""";
        var json = $$"""
            { "EntityTypes": [
              { "Id": 1, "Name": "Item",
                "Fields": [
                  { "Id": 1, "Name": "Id", "Type": "Int64" },
                  { "Id": 2, "Name": "Code", "Type": "{{type}}", "Nullable": {{(nullable ? "true" : "false")}} }
                ]{{key}} }
            ] }
            """;
        TestData.ExpectError(LatticeErrorEnum.InvalidSchema, () => LatticeSchema.Compile(json));
    }

    [Fact(Skip = TestSupport.CompositeKeys.Pending)]
    public void Key_order_is_physical_but_only_ordered_storage_types_affect_the_referring_layout()
    {
        var original = Schema();
        var reversed = Schema(key: "2,1");
        var wider = Schema(width: "Int64");
        var differentTarget = Schema(target: "Other");
        var comparison = Schema(comparison: "OrdinalIgnoreCase");
        var open = Schema(open: true);

        foreach (var changed in new[] { reversed, wider, differentTarget, comparison, open })
        {
            Assert.NotEqual(original.Fingerprint, changed.Fingerprint);
        }

        Assert.NotEqual(Layout(original, 0), Layout(reversed, 0));
        Assert.NotEqual(Layout(original, 2), Layout(reversed, 2));
        Assert.NotEqual(Layout(original, 2), Layout(wider, 2));
        Assert.Equal(Layout(original, 2), Layout(differentTarget, 2));
        Assert.Equal(Layout(original, 2), Layout(comparison, 2));
        Assert.Equal(Layout(original, 0), Layout(comparison, 0));
        Assert.Equal(Layout(original, 2), Layout(open, 2));

        var sameWidths = Schema(key: "1,3");
        var swapped = Schema(key: "3,1");
        Assert.NotEqual(sameWidths.Fingerprint, swapped.Fingerprint);
        Assert.NotEqual(Layout(sameWidths, 0), Layout(swapped, 0));
        Assert.Equal(Layout(sameWidths, 2), Layout(swapped, 2));
    }

    private static LatticeFingerprint Layout(LatticeSchema schema, int index) => schema.EntityTypes[index].LayoutFingerprint;

    private static LatticeSchema Schema(string key = "1,2", string width = "Int32", string target = "Target",
        string comparison = "Ordinal", bool open = false) => LatticeSchema.Compile($$"""
        {
          "Enums": [ { "Id": 1, "Name": "Mode", "Open": {{(open ? "true" : "false")}}, "Members": [ { "Name": "A", "Value": 1 } ] } ],
          "EntityTypes": [
            {
              "Id": 1, "Name": "Target",
              "Fields": [
                { "Id": 1, "Name": "Number", "Type": "{{width}}" },
                { "Id": 2, "Name": "Code", "Type": "String", "Comparison": "{{comparison}}" },
                { "Id": 3, "Name": "Sequence", "Type": "Int32" }
              ], "PrimaryKey": [{{key}}]
            },
            {
              "Id": 2, "Name": "Other",
              "Fields": [ { "Id": 4, "Name": "Number", "Type": "Int32" }, { "Id": 5, "Name": "Code", "Type": "String" } ],
              "PrimaryKey": [4,5]
            },
            {
              "Id": 3, "Name": "Source",
              "Fields": [
                { "Id": 1, "Name": "Id", "Type": "Int32" },
                { "Id": 2, "Name": "Owner", "Type": "Reference", "EntityType": "{{target}}" },
                { "Id": 3, "Name": "State", "Type": "Enum", "Enum": "Mode" }
              ], "PrimaryKey": [1]
            }
          ]
        }
        """);
}
