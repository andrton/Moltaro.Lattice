using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Collections;
using Moltaro.Lattice.Engine.Tests.Engine.Entities;
using Moltaro.Lattice.Engine.Tests.Engine.Replication;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.TestSupport.Persistence;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence;

// The same cases exercise replication and recovery. Their source tests compare
// the key parts and collection shapes with the supported sets.
public sealed class JournalValueTests
{
    [Fact]
    public void The_journal_cases_cover_each_key_encoding_and_declared_value_kind()
    {
        var encodings = Enum.GetNames<LatticeStringEncodingEnum>();
        var supported = from key in Enum.GetValues<LatticeFieldTypeEnum>().Where(FieldTypes.CanBeKey)
                        from encoding in encodings
                        select (key, encoding);
        Assert.Equal(supported.Order(), RelocatedCollectionMatrixTests.KeyEncodings.Select(row => row.Data).Order());

        var declarations = new HashSet<(string Encoding, LatticeFieldTypeEnum Type)>();
        foreach (var row in ScalarContextTransferTests.Cases)
        {
            var (family, type, encoding) = row.Data;
            var samples = ScalarContextSamples.Of(family, type, encoding);
            var schema = ScalarContextTransferTests.Compile(samples, encoding);
            foreach (var field in schema.EntityTypes[0].Fields)
            {
                declarations.Add((encoding, field.Declaration.Type));
            }
        }

        var expected = from encoding in encodings
                       from type in Enum.GetValues<LatticeFieldTypeEnum>()
                       select (encoding, type);
        Assert.Equal(expected.Order(), declarations.Order());
    }

    [Theory(Skip = PersistenceSkip.DurableCommit)]
    [MemberData(nameof(CompositeTransferTests.Cases), MemberType = typeof(CompositeTransferTests))]
    public async Task Reopen_preserves_every_part_of_composite_keys_and_references_under_both_text_comparisons(
        string encoding, string storage)
    {
        var provider = new ControlledProvider();
        var schema = CompositeTransferTests.Schema(encoding, storage);
        var type = schema.EntityTypes[0];
        var record = new LatticeRecord(type);
        foreach (var field in type.PrimaryKey)
        {
            record[field.Name] = field.Name switch
            {
                "Code" => "Case\0é",
                "Name" => new string('s', 65) + "😀",
                _ => ReplicatedCollectionShapeTests.KeyOf(field.Declaration.Type, 0),
            };
        }

        var parts = type.PrimaryKey.Select(field => LatticeKeyPart.From(record[field.Name]!)).ToArray();
        var original = PrimaryKey.Create(parts);
        record["Parent"] = original;
        parts[^1] = new string('ſ', 65) + "😀";
        var equivalent = PrimaryKey.Create(parts);
        parts[^2] = "case\0é";
        var distinct = PrimaryKey.Create(parts);
        await using (var master = await LatticeDatabase.OpenAsync(provider.Options(schema)))
        {
            var items = master.Set("Item");
            await items.InsertAsync(record);
            var edit = items.CreateUpdate(equivalent);
            edit.Assign("Parent", distinct);
            await edit.CommitAsync();
        }

        await using var reopened = await LatticeDatabase.OpenAsync(provider.Options());
        var recovered = reopened.Set("Item");
        var found = recovered.Get(equivalent)!;
        Assert.Null(recovered.Get(distinct));
        foreach (var field in type.PrimaryKey)
        {
            Assert.Equal(record[field.Name], found[field.Name]);
        }

        Assert.Equal(distinct, found.Get<PrimaryKey>("Parent"));
    }

    [Theory(Skip = PersistenceSkip.DurableCommit)]
    [MemberData(nameof(CompositeTransferTests.Cases), MemberType = typeof(CompositeTransferTests))]
    public async Task Reopen_preserves_the_spelling_and_comparison_of_scalar_text_keys_at_each_size(
        string encoding, string storage)
    {
        foreach (var comparison in Enum.GetValues<LatticeStringComparisonEnum>())
        {
            var schema = LatticeSchema.Compile($$"""
                {
                  "StringEncoding": "{{encoding}}",
                  "EntityTypes": [
                    { "Id": 1, "Name": "Item", "PrimaryKey": [1], "Fields": [
                      { "Id": 1, "Name": "Id", "Type": "String", "StringStorage": "{{storage}}", "Comparison": "{{comparison}}" }
                    ] }
                  ]
                }
                """);
            var provider = new ControlledProvider();
            await using (var master = await LatticeDatabase.OpenAsync(provider.Options(schema)))
            {
                var items = master.Set("Item");
                foreach (var row in TextKeyTests.KeyLengths)
                {
                    var key = TextKeyTests.KeyOf(row.Data, 'a');
                    await items.InsertAsync(new LatticeRecord(items.EntityType) { ["Id"] = key });
                }
            }

            await using var reopened = await LatticeDatabase.OpenAsync(provider.Options());
            var recovered = reopened.Set("Item");
            foreach (var row in TextKeyTests.KeyLengths)
            {
                var key = TextKeyTests.KeyOf(row.Data, 'a');
                Assert.Equal(key, recovered.Get(key)!["Id"]);
                var alias = TextKeyTests.KeyOf(row.Data, 'A');
                var same = key == alias || comparison == LatticeStringComparisonEnum.OrdinalIgnoreCase;
                Assert.Equal(same ? key : null, recovered.Get(alias)?.Get<string>("Id"));
            }
        }
    }

    [Theory(Skip = PersistenceSkip.DurableCommit)]
    [MemberData(nameof(ScalarContextTransferTests.Cases), MemberType = typeof(ScalarContextTransferTests))]
    public async Task Reopen_preserves_scalar_bits_and_nulls_in_each_legal_nested_context(
        string family, LatticeFieldTypeEnum type, string encoding)
    {
        var samples = ScalarContextSamples.Of(family, type, encoding);
        var schema = ScalarContextTransferTests.Compile(samples, encoding);
        var provider = new ControlledProvider();
        await using (var master = (EngineDatabase)await LatticeDatabase.OpenAsync(provider.Options(schema)))
        {
            using var batch = master.CreateWriteBatch();
            for (var index = 0; index < samples.Values.Length; index++)
            {
                var value = samples.Values[index];
                batch.Insert(ScalarContextTransferTests.Record(master, index, value,
                    index % 2 == 0 ? null : value, samples.HasEquality));
            }

            await batch.CommitAsync();
        }

        await using var reopened = await LatticeDatabase.OpenAsync(provider.Options());
        var items = reopened.Set("Item");
        for (var index = 0; index < samples.Values.Length; index++)
        {
            var value = samples.Values[index];
            ScalarContextTransferTests.Expect(items, index, value, index % 2 == 0 ? null : value, samples.HasEquality);
        }
    }

    [Theory(Skip = PersistenceSkip.DurableCommit)]
    [MemberData(nameof(RelocatedCollectionMatrixTests.KeyEncodings), MemberType = typeof(RelocatedCollectionMatrixTests))]
    public async Task Reopen_recovers_every_distinct_collection_form_for_each_scalar_key(
        LatticeFieldTypeEnum key, string encoding)
    {
        var plan = RelocatedCollectionMatrixTests.BuildPlan(key, encoding);
        var provider = new ControlledProvider();
        await using (var master = (EngineDatabase)await LatticeDatabase.OpenAsync(provider.Options(plan.Schema)))
        {
            var first = plan.Rows[0];
            var items = master.Set(first.Entity);
            await items.InsertAsync(RelocatedCollectionMatrixTests.Record(master, first, stamp: 0, salt: 0));
            Assert.True((await items.DeleteAsync(first.Key)).Changed);

            using var batch = master.CreateWriteBatch();
            foreach (var row in plan.Rows)
            {
                batch.Insert(RelocatedCollectionMatrixTests.Record(master, row, stamp: 1, salt: 1));
            }

            await batch.CommitAsync();
        }

        await using var reopened = (EngineDatabase)await LatticeDatabase.OpenAsync(provider.Options());
        var locations = RelocatedCollectionMatrixTests.Locate(reopened);
        foreach (var row in plan.Rows)
        {
            var expected = RelocatedCollectionMatrixTests.ExpectedValues(reopened.Schema, row, salt: 1);
            RelocatedCollectionMatrixTests.ExpectOwned(reopened.Set(row.Entity), row, stamp: 1, expected);
            Assert.Equal(row.Shape, locations.Targets[row.Ordinal].Shape);
        }
    }
}
