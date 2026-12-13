namespace Moltaro.Lattice.Tests.Keys;

public sealed class TextPairTests
{
    [Theory(Skip = TestSupport.CompositeKeys.Pending)]
    [InlineData("Utf8")]
    [InlineData("Utf16")]
    public async Task Adjacent_texts_never_share_identity_by_concatenation_even_with_embedded_zeroes(string encoding)
    {
        var schema = LatticeSchema.Compile($$"""
            {
              "StringEncoding": "{{encoding}}",
              "EntityTypes": [
                {
                  "Id": 1, "Name": "Pair",
                  "Fields": [
                    { "Id": 1, "Name": "First", "Type": "String", "Comparison": "OrdinalIgnoreCase" },
                    { "Id": 2, "Name": "Last", "Type": "String" },
                    { "Id": 3, "Name": "Number", "Type": "Int32" }
                  ],
                  "PrimaryKey": [1,2]
                }
              ]
            }
            """);
        await using var master = await TestData.OpenMasterAsync(MasterAndChild.Loopback, schema);
        var pairs = master.Set("Pair");
        const string left = "480ab88b-f1ec-467f-81f9-4bab0b061e7b";
        const string right = "c132fc1a-c01a-4597-94a4-e97851ef9e50";
        (string First, string Last)[] values =
        [
            ("a", "bc"), ("ab", "c"), ("a\0", "b"), ("a", "\0b"), ("", "abc"), ("abc", ""), ("", ""),
            (left, right), (right, left), (left, right.ToUpperInvariant()),
        ];
        using var batch = master.CreateWriteBatch();
        for (var i = 0; i < values.Length; i++)
        {
            batch.Insert(new LatticeRecord(pairs.EntityType)
            {
                ["First"] = values[i].First,
                ["Last"] = values[i].Last,
                ["Number"] = i,
            });
        }

        await batch.CommitAsync();
        await using var child = await TestData.OpenChildAsync(master.ListenUri!);
        for (var i = 0; i < values.Length; i++)
        {
            var key = PrimaryKey.Create(values[i].First.ToUpperInvariant(), values[i].Last);
            Assert.Equal(i, pairs.Get(key)!["Number"]);
            Assert.Equal(i, child.Set("Pair").Get(key)!["Number"]);
            await child.Set("Pair").DeleteAsync(key);
            Assert.Null(pairs.Get(key));
        }

        Assert.Empty(pairs.Enumerate());
    }
}
