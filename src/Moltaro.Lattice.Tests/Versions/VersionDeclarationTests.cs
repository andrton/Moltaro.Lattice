namespace Moltaro.Lattice.Tests.Versions;

// An entity type names its version in the JSON schema, and only there: one top-level Int64 or
// String field that is not a key field and is in no index. Anything else is refused when the
// schema compiles. The declaration is part of the schema fingerprint and of the saved form; it
// changes no layout, so the layout fingerprint stays as it is.
public sealed class VersionDeclarationTests
{
    private const string Json = """
        {
          "OwnedTypes": [
            { "Id": 1, "Name": "Address", "Fields": [ { "Id": 1, "Name": "Stamp", "Type": "Int64" } ] }
          ],
          "EntityTypes": [
            {
              "Id": 1, "Name": "Ledger", "Version": "Version",
              "Fields": [
                { "Id": 1, "Name": "Id", "Type": "Int64" },
                { "Id": 2, "Name": "Name", "Type": "String" },
                { "Id": 3, "Name": "Version", "Type": "Int64" },
                { "Id": 4, "Name": "Stamp", "Type": "String", "Nullable": true },
                { "Id": 5, "Name": "Code", "Type": "Int32" },
                { "Id": 6, "Name": "Token", "Type": "Guid" },
                { "Id": 7, "Name": "Home", "Type": "Owned", "OwnedType": "Address" },
                { "Id": 8, "Name": "Counts", "Type": "List", "Element": { "Type": "Int64" } }
              ],
              "PrimaryKey": [1],
              "Indexes": [ { "Id": 1, "Name": "ByName", "Fields": [2] } ]
            },
            {
              "Id": 2, "Name": "Note",
              "Fields": [ { "Id": 1, "Name": "Id", "Type": "Int64" }, { "Id": 2, "Name": "Text", "Type": "String" } ],
              "PrimaryKey": [1]
            }
          ]
        }
        """;

    [Fact]
    public void Entity_type_names_an_Int64_or_a_String_field_as_its_version_and_one_without_has_none()
    {
        var schema = LatticeSchema.Compile(Json);
        var withString = LatticeSchema.Compile(Descriptor.With(Json, "'Version': 'Version'", "'Version': 'Stamp'"));

        Assert.True(schema.TryGetEntityType("Ledger", out var ledger));
        Assert.Equal("Version", ledger.Version?.Name);
        Assert.Equal(LatticeFieldTypeEnum.Int64, ledger.Version?.Declaration.Type);

        Assert.True(withString.TryGetEntityType("Ledger", out var stamped));
        Assert.Equal("Stamp", stamped.Version?.Name);
        Assert.Equal(LatticeFieldTypeEnum.String, stamped.Version?.Declaration.Type);

        Assert.True(schema.TryGetEntityType("Note", out var note));
        Assert.Null(note.Version);
    }

    [Theory]
    [InlineData("Missing")]
    [InlineData("version")]
    [InlineData("Home.Stamp")]
    [InlineData("")]
    public void Version_that_names_no_field_of_the_entity_type_is_refused_when_the_schema_compiles(string name)
    {
        var exception = Descriptor.ExpectRefused(Json, "'Version': 'Version'", $"'Version': '{name}'");

        Assert.Contains("names no field", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Code", "Int32")]
    [InlineData("Token", "Guid")]
    [InlineData("Home", "Owned")]
    [InlineData("Counts", "List")]
    public void Version_that_names_a_field_of_another_type_is_refused_when_the_schema_compiles(string name, string type)
    {
        var exception = Descriptor.ExpectRefused(Json, "'Version': 'Version'", $"'Version': '{name}'");

        Assert.Contains($"is a {type} field", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Key_field_is_not_a_version()
    {
        var exception = Descriptor.ExpectRefused(Json, "'Version': 'Version'", "'Version': 'Id'");

        Assert.Contains("primary key", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("'Fields': [2] }", "'Fields': [3] }")]
    [InlineData("'Fields': [2] }", "'Fields': [2, 3] }")]
    public void Field_in_an_index_is_not_a_version(string part, string replacement)
    {
        var exception = Descriptor.ExpectRefused(Json, part, replacement);

        Assert.Contains("is in index 'ByName'", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Declaration_of_the_version_is_part_of_the_schema_fingerprint()
    {
        var schema = LatticeSchema.Compile(Json);
        var again = LatticeSchema.Compile(Json);
        var without = LatticeSchema.Compile(Descriptor.With(Json, "'Name': 'Ledger', 'Version': 'Version',", "'Name': 'Ledger',"));
        var another = LatticeSchema.Compile(Descriptor.With(Json, "'Version': 'Version'", "'Version': 'Stamp'"));

        Assert.Equal(schema.Fingerprint, again.Fingerprint);
        Assert.NotEqual(schema.Fingerprint, without.Fingerprint);
        Assert.NotEqual(schema.Fingerprint, another.Fingerprint);
        Assert.NotEqual(without.Fingerprint, another.Fingerprint);
    }

    [Fact]
    public void Declaration_of_the_version_leaves_the_layout_fingerprint_unchanged()
    {
        var schema = LatticeSchema.Compile(Json);
        var without = LatticeSchema.Compile(Descriptor.With(Json, "'Name': 'Ledger', 'Version': 'Version',", "'Name': 'Ledger',"));
        var another = LatticeSchema.Compile(Descriptor.With(Json, "'Version': 'Version'", "'Version': 'Stamp'"));

        Assert.True(schema.TryGetEntityType("Ledger", out var versioned));
        Assert.True(without.TryGetEntityType("Ledger", out var unversioned));
        Assert.True(another.TryGetEntityType("Ledger", out var stamped));
        Assert.Equal(unversioned.LayoutFingerprint, versioned.LayoutFingerprint);
        Assert.Equal(unversioned.LayoutFingerprint, stamped.LayoutFingerprint);
    }

    [Fact]
    public void Saved_and_loaded_schema_keeps_the_version_of_each_entity_type()
    {
        var compiled = LatticeSchema.Compile(Json);
        using var stream = new MemoryStream();
        compiled.Save(stream);
        stream.Position = 0;

        var loaded = LatticeSchema.Load(stream);

        Assert.True(loaded.TryGetEntityType("Ledger", out var ledger));
        Assert.Equal("Version", ledger.Version?.Name);
        Assert.True(loaded.TryGetEntityType("Note", out var note));
        Assert.Null(note.Version);
        Assert.Equal(compiled.Fingerprint, loaded.Fingerprint);
    }
}
