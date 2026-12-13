using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Collections;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.Storage;
using Moltaro.Lattice.Storage.Roots;
using Moltaro.Lattice.Storage.Values;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication;

public sealed class CompositeTextTransferTests
{
    // Each nonempty reference changes only its last character. The last row
    // puts that difference beyond the first chunk in both encodings.
    private static readonly int[] Lengths = [0, 4, 65, 4097, 65_505];

    [Theory(Skip = TestSupport.CompositeKeys.Pending)]
    [MemberData(nameof(CompositeTransferTests.Cases), MemberType = typeof(CompositeTransferTests))]
    public async Task Load_and_forwarding_preserve_each_form_of_identity_indexed_and_unindexed_reference_text(string encoding, string storage)
    {
        await using var master = await ReplicationNodes.OpenMasterAsync(Schema(encoding, storage));
        var source = master.Set("Item");
        foreach (var length in Lengths)
        {
            var parent = Parent(length, 'a');
            await source.InsertAsync(new LatticeRecord(source.EntityType)
            {
                ["Id"] = length,
                ["Name"] = Text(length, 'i'),
                ["Parent"] = parent,
                ["Indexed"] = parent,
            });
        }

        await using var child = await ReplicationNodes.OpenChildAsync(master.ListenUri!);
        var mirror = child.Set("Item");
        Expect(master, 'a');
        Expect(child, 'a');

        foreach (var length in Lengths)
        {
            var edit = mirror.CreateUpdate(Key(length));
            var parent = Parent(length, 'b');
            edit.Assign("Parent", parent);
            edit.Assign("Indexed", parent);
            await edit.CommitAsync();
        }

        Expect(master, 'b');
        Expect(child, 'b');

        var last = Lengths[^1];
        var clear = mirror.CreateUpdate(Key(last));
        var change = clear.Assign<PrimaryKey?>("Indexed", null);
        await clear.CommitAsync();
        Assert.True(change.Changed);
        foreach (var node in new[] { master, child })
        {
            var items = node.Set("Item");
            var row = items.Get(Key(last))!;
            Assert.Null(row["Indexed"]);
            Assert.Equal(Parent(last, 'b'), row["Parent"]);
            var index = items.Index("ByParent");
            Assert.Empty(index.Find(IndexKey.Equal(Parent(last, 'b'))));
            Assert.Equal(last, Assert.Single(index.Find(IndexKey.Equal<PrimaryKey?>(null)))["Id"]);
        }

        void Expect(EngineDatabase node, char suffix)
        {
            var items = node.Set("Item");
            var shapes = new Dictionary<int, string[]>();
            node.ForEachLiveRoot((arena, layout, _, root) =>
            {
                var reader = new RootReader(arena, layout, root);
                var length = (int)reader.GetInteger(layout.EntityType.GetField("Id"));
                Assert.Equal(3, layout.DescriptorCount);
                var descriptors = arena.Payload(root)[(layout.DescriptorOffset - BlockHeader.Size)..];
                var actual = new string[layout.DescriptorCount];
                for (var i = 0; i < actual.Length; i++)
                {
                    var value = ResidentDescriptor.Read(descriptors[(i * ValueBlocks.DescriptorSize)..]);
                    actual[i] = Shape(arena, value);
                }

                shapes.Add(length, actual);
            });

            // The three descriptors follow field order. An unindexed reference
            // keeps plain text even for a target with dictionary storage.
            string[] plain = ["EmptyInline", "Inline", "Block", "ByteDirectory/OneChunk", "ByteDirectory/MultipleChunks"];
            string[] shared = ["EmptyInline", "SharedText", "SharedText", "SharedTextDirectory/OneChunk", "SharedTextDirectory/MultipleChunks"];
            Assert.Equal(storage == "Dictionary" ? shared : plain, Lengths.Select(length => shapes[length][0]));
            Assert.Equal(plain, Lengths.Select(length => shapes[length][1]));

            // Indexed references share only long text.
            string[] indexed = ["EmptyInline", "Inline", .. shared[2..]];
            Assert.Equal(indexed, Lengths.Select(length => shapes[length][2]));

            foreach (var length in Lengths)
            {
                var row = items.Get(Key(length))!;
                Assert.Equal(Text(length, 'i'), row["Name"]);
                var expected = Parent(length, suffix);
                Assert.Equal(expected, row["Parent"]);
                Assert.Equal(expected, row["Indexed"]);
                var index = items.Index("ByParent");
                Assert.Equal(length, Assert.Single(index.Find(IndexKey.Equal(expected)))["Id"]);
                Assert.Empty(index.Find(IndexKey.Equal(Parent(length, suffix == 'a' ? 'b' : 'a'))));
            }
        }
    }

    private static string Text(int length, char suffix) => length == 0 ? "" : new string('s', length - 1) + suffix;

    private static PrimaryKey Key(int length) => PrimaryKey.Create(length, Text(length, 'i'));

    private static PrimaryKey Parent(int length, char suffix) =>
        PrimaryKey.Create(length == 0 ? (int)suffix : length, Text(length, suffix));

    private static string Shape(Arena arena, ValueDescriptor value)
    {
        if (value.Kind != DescriptorKindEnum.Text)
        {
            return CollectionMatrixProfile.ActualShape(arena, value);
        }

        var address = arena.Texts.AddressOf(value.Location);
        if (arena.Header(address).Kind == BlockKindEnum.SharedText)
        {
            return "SharedText";
        }

        Assert.Equal(BlockKindEnum.SharedTextDirectory, arena.Header(address).Kind);
        return arena.Payload(address).Length == ValueBlocks.DescriptorSize
            ? "SharedTextDirectory/OneChunk"
            : "SharedTextDirectory/MultipleChunks";
    }

    private static LatticeSchema Schema(string encoding, string storage) => LatticeSchema.Compile($$"""
        {
          "StringEncoding": "{{encoding}}",
          "EntityTypes": [{
            "Id": 1, "Name": "Item",
            "Fields": [
              { "Id": 1, "Name": "Id", "Type": "Int32" },
              { "Id": 2, "Name": "Name", "Type": "String", "StringStorage": "{{storage}}" },
              { "Id": 3, "Name": "Parent", "Type": "Reference", "EntityType": "Item" },
              { "Id": 4, "Name": "Indexed", "Type": "Reference", "EntityType": "Item", "Nullable": true }
            ],
            "PrimaryKey": [1,2],
            "Indexes": [ { "Id": 1, "Name": "ByParent", "Fields": [4] } ]
          }]
        }
        """);
}
