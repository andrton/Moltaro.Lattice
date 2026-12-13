using Moltaro.Lattice.Access;
using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication;

public sealed class CompositeTransferTests
{
    public static TheoryData<string, string> Cases => new()
    {
        { "Utf8", "Plain" },
        { "Utf8", "Dictionary" },
        { "Utf16", "Plain" },
        { "Utf16", "Dictionary" },
    };

    [Fact(Skip = TestSupport.CompositeKeys.Pending)]
    public void The_transfer_cases_cover_every_key_kind_with_every_string_encoding_comparison_and_storage()
    {
        var supported = from encoding in Enum.GetValues<LatticeStringEncodingEnum>()
                        from storage in Enum.GetValues<LatticeStringStorageEnum>()
                        select (encoding.ToString(), storage.ToString());
        Assert.Equal(supported.Order(), Cases.Select(row => row.Data).Order());

        foreach (var row in Cases)
        {
            var (encoding, storage) = row.Data;
            var parts = Schema(encoding, storage).EntityTypes[0].PrimaryKey.Select(field => field.Declaration);
            var kinds = Enum.GetValues<LatticeFieldTypeEnum>().Where(FieldTypes.CanBeKey);
            Assert.Equal(kinds.Order(), parts.Select(part => part.Type).Distinct().Order());
            var strings = parts.Where(part => part.Type == LatticeFieldTypeEnum.String);
            Assert.Equal(Enum.GetValues<LatticeStringComparisonEnum>(), strings.Select(part => part.Comparison!.Value).Order());
            Assert.All(strings, part => Assert.Equal(storage, part.StringStorage.ToString()));
        }
    }

    [Theory(Skip = TestSupport.CompositeKeys.Pending)]
    [MemberData(nameof(Cases))]
    public async Task The_initial_load_and_a_forwarded_edit_preserve_all_parts_of_the_identity_and_reference(string encoding, string storage)
    {
        var id = Guid.Parse("36ff6bb7-b032-49d5-9366-06e87d900fbb");
        var name = new string('s', 65) + "😀";
        var alias = new string('ſ', 65) + "😀";
        const string Code = "A\0é";
        const ulong Number = 0xfedcba9876543210UL;
        var key = Key(alias, Number);
        var original = Key(name, Number - 1);
        var edited = Key(alias, Number - 2);

        await using var master = await ReplicationNodes.OpenMasterAsync(Schema(encoding, storage));
        var source = master.Set("Item");
        var item = new LatticeRecord(source.EntityType)
        {
            ["Tiny"] = sbyte.MinValue,
            ["Small"] = byte.MaxValue,
            ["Short"] = short.MinValue,
            ["Word"] = ushort.MaxValue,
            ["Int"] = int.MinValue,
            ["Count"] = uint.MaxValue,
            ["Long"] = long.MinValue,
            ["Number"] = Number,
            ["Id"] = id,
            ["Code"] = Code,
            ["Name"] = name,
            ["Parent"] = original,
        };
        await source.InsertAsync(item);
        await using var child = await ReplicationNodes.OpenChildAsync(master.ListenUri!);
        var mirror = child.Set("Item");
        Expect(mirror.Get(key)!, original);

        var edit = mirror.CreateUpdate(key);
        edit.Assign("Parent", edited);
        await edit.CommitAsync();
        Expect(source.Get(key)!, edited);
        Expect(mirror.Get(key)!, edited);

        PrimaryKey Key(string text, ulong number) =>
            PrimaryKey.Create(sbyte.MinValue, byte.MaxValue, short.MinValue, ushort.MaxValue,
                int.MinValue, uint.MaxValue, long.MinValue, number, id, Code, text);

        void Expect(LatticeRecord record, PrimaryKey parent)
        {
            foreach (var field in source.EntityType.PrimaryKey)
            {
                Assert.Equal(item[field.Name], record[field.Name]);
            }

            Assert.Equal(parent, record.Get<PrimaryKey>("Parent"));
        }
    }

    private static LatticeSchema Schema(string encoding, string storage) => LatticeSchema.Compile($$"""
        {
          "StringEncoding": "{{encoding}}",
          "EntityTypes": [
            {
              "Id": 1, "Name": "Item",
              "Fields": [
                { "Id": 1, "Name": "Tiny", "Type": "Int8" },
                { "Id": 2, "Name": "Small", "Type": "UInt8" },
                { "Id": 3, "Name": "Short", "Type": "Int16" },
                { "Id": 4, "Name": "Word", "Type": "UInt16" },
                { "Id": 5, "Name": "Int", "Type": "Int32" },
                { "Id": 6, "Name": "Count", "Type": "UInt32" },
                { "Id": 7, "Name": "Long", "Type": "Int64" },
                { "Id": 8, "Name": "Number", "Type": "UInt64" },
                { "Id": 9, "Name": "Id", "Type": "Guid" },
                { "Id": 10, "Name": "Code", "Type": "String", "StringStorage": "{{storage}}" },
                { "Id": 11, "Name": "Name", "Type": "String", "StringStorage": "{{storage}}", "Comparison": "OrdinalIgnoreCase" },
                { "Id": 12, "Name": "Parent", "Type": "Reference", "EntityType": "Item" }
              ],
              "PrimaryKey": [1,2,3,4,5,6,7,8,9,10,11]
            }
          ]
        }
        """);
}
