using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Replication;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.Storage;
using Moltaro.Lattice.Storage.Roots;
using Moltaro.Lattice.Storage.Values;

namespace Moltaro.Lattice.Engine.Tests.Engine.Collections;

public sealed class CompositeMemberTransferTests
{
    // At 24,000 bytes per member, two packed entries need one chunk and three
    // need two. At 410 * 80 bytes including inline room, only one record fits.
    public static TheoryData<string, int, int, string> Cases => new()
    {
        { "Guid", 2, 1, "Inline" },
        { "Guid", 2, 3, "Block" },
        { "Guid", 2, 9, "Slots/Block" },
        { "Guid", 1500, 2, "ByteDirectory/OneChunk" },
        { "Guid", 1500, 3, "ByteDirectory/MultipleChunks" },
        { "String", 410, 2, "RecordDirectory" },
    };

    [Fact(Skip = TestSupport.CompositeKeys.Pending)]
    public void The_compact_cases_cover_every_directory_form_of_a_Set_or_Map()
    {
        string[] directories = ["ByteDirectory/OneChunk", "ByteDirectory/MultipleChunks", "RecordDirectory"];
        var reached = Cases.Select(row => row.Data)
            .Where(row => row.Item3 <= CollectionLookup.MostCompactEntries && row.Item4.Contains("Directory", StringComparison.Ordinal));
        Assert.Equal(directories.Order(), reached.Select(row => row.Item4).Order());
    }

    [Theory(Skip = TestSupport.CompositeKeys.Pending)]
    [MemberData(nameof(Cases))]
    public async Task Composite_members_keep_every_part_during_load_and_forwarded_removal_and_insertion(
        string type, int width, int count, string shape)
    {
        await using var master = await ReplicationNodes.OpenMasterAsync(Schema(type, width));
        var source = master.Set("Item");
        var region = Guid.Parse("36ff6bb7-b032-49d5-9366-06e87d900fbb");
        var key = PrimaryKey.Create(99, region);
        var members = Enumerable.Range(0, count + 1).Select(Member).ToArray();
        await source.InsertAsync(new LatticeRecord(source.EntityType)
        {
            ["Id"] = 99L,
            ["Region"] = region,
            ["Seen"] = members.Take(count).ToHashSet(),
            ["Ranks"] = Enumerable.Range(0, count).ToDictionary(i => members[i]),
        });

        await using var child = await ReplicationNodes.OpenChildAsync(master.ListenUri!);
        Expect(master, first: 0);
        Expect(child, first: 0);

        var edit = child.Set("Item").CreateUpdate(key);
        edit.SetRemove("Seen", members[0]);
        edit.MapRemove("Ranks", members[0]);
        edit.SetAdd("Seen", members[count]);
        edit.MapSet("Ranks", members[count], count);
        await edit.CommitAsync();
        Expect(master, first: 1);
        Expect(child, first: 1);

        // A separate commit replaces the value of an existing entry. Its key
        // must survive intact even when the packed key spans two chunks.
        var replace = child.Set("Item").CreateUpdate(key);
        var changed = replace.MapSet("Ranks", members[count], -1);
        await replace.CommitAsync();
        Assert.True(changed.Changed);
        foreach (var node in new[] { master, child })
        {
            var ranks = node.Set("Item").Get(key)!.Get<Dictionary<PrimaryKey, int>>("Ranks")!;
            Assert.Equal(count, ranks.Count);
            Assert.Equal(members[count], Assert.Single(ranks, pair => pair.Value == -1).Key);
            for (var i = 1; i < count; i++)
            {
                Assert.Equal(i, ranks[members[i]]);
            }
        }

        PrimaryKey Member(int number)
        {
            var parts = new LatticeKeyPart[width];
            for (var i = 0; i < width; i++)
            {
                var suffix = i == width - 1 ? number : 0;
                parts[i] = type == "Guid" ? new Guid(i, (short)suffix, 0, 1, 2, 3, 4, 5, 6, 7, 8) : $"p{i}-{suffix}";
            }

            return PrimaryKey.Create(parts);
        }

        void Expect(EngineDatabase node, int first)
        {
            var set = node.Set("Item");
            var item = set.Get(key)!;
            Assert.Equal(99L, item["Id"]);
            Assert.Equal(region, item["Region"]);
            Assert.Null(set.Get(PrimaryKey.Create(99, Guid.Empty)));
            var seen = item.Get<HashSet<PrimaryKey>>("Seen")!;
            var ranks = item.Get<Dictionary<PrimaryKey, int>>("Ranks")!;
            Assert.Equal(count, seen.Count);
            Assert.Equal(count, ranks.Count);
            Assert.True(set.TryView(key, view =>
            {
                var values = view["Seen"].Set;
                var map = view["Ranks"].Map;
                for (var i = first; i < first + count; i++)
                {
                    Assert.Contains(members[i], seen);
                    Assert.Equal(i, ranks[members[i]]);
                    Assert.True(values.Contains(members[i]));
                    Assert.True(map.TryGetValue(members[i], out var rank));
                    Assert.Equal(i, rank.Get<int>());
                }

                var absent = first == 0 ? members[count] : members[0];
                Assert.False(map.TryGetValue(absent, out _));
                return values.Contains(absent);
            }, out var found));
            Assert.False(found);

            var actual = new List<string>();
            node.ForEachLiveRoot((arena, layout, _, root) =>
            {
                foreach (var name in new[] { "Seen", "Ranks" })
                {
                    var offset = layout.StoredFieldOf(layout.EntityType.GetField(name)).Offset;
                    var value = ResidentDescriptor.Read(arena.Payload(root)[(offset - BlockHeader.Size)..]);
                    actual.Add(CollectionMatrixProfile.ActualShape(arena, value));
                }
            });
            Assert.Equal([shape, shape], actual);
        }
    }

    private static LatticeSchema Schema(string type, int width)
    {
        var ids = Enumerable.Range(1, width);
        var fields = ids.Select(id => $$"""{ "Id": {{id}}, "Name": "Part{{id}}", "Type": "{{type}}" }""");
        return LatticeSchema.Compile($$"""
            {
              "EntityTypes": [
                {
                  "Id": 1, "Name": "Target",
                  "Fields": [{{string.Join(", ", fields)}}],
                  "PrimaryKey": [{{string.Join(", ", ids)}}]
                },
                {
                  "Id": 2, "Name": "Item",
                  "Fields": [
                    { "Id": 1, "Name": "Id", "Type": "Int64" },
                    { "Id": 2, "Name": "Region", "Type": "Guid" },
                    { "Id": 3, "Name": "Seen", "Type": "Set",
                      "Element": { "Type": "Reference", "EntityType": "Target" } },
                    { "Id": 4, "Name": "Ranks", "Type": "Map",
                      "Key": { "Type": "Reference", "EntityType": "Target" }, "Value": { "Type": "Int32" } }
                  ],
                  "PrimaryKey": [1,2]
                }
              ]
            }
            """);
    }
}
