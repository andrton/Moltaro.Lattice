using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.Splits;

// The schema of the tests of the split at the insert point, in a UTF-8 database, beside the entity types of
// IndexSchema, whose Counted gives ByNumber, an index of one fixed part of 16 bytes: 61 entries fill a leaf,
// and its leaf credit and threshold of a run are 29.
// - Named: the key Id and Name, a String compared without case, in the index ByName. An entry takes 11
//   bytes and the text with its offset, 21 for a text of 10 bytes and 75 for one of 64, the widest; leaf
//   credit and threshold 5. A rename under another case rewrites the entry at its place.
// - Pair: the key Id, Number, a nullable Int64, and Name, a nullable String, in the index ByNumberAndName,
//   for a null in either part of a key.
// - Member: the key Id, Login and Region, Strings compared ordinally, in the indexes ByLogin and
//   ByRegionAndLogin: the users of the reference fixture, whose logins ascend with their identities in 16
//   regions chosen at random, so that a load makes 16 interleaved runs in ByRegionAndLogin.
// - Team: the key Id and Name, a String compared ordinally, in the unique index ByName: the groups of the
//   reference fixture, which the write trace renames to names in capitals, all of which sort before the
//   old ones, and back.
internal static class SplitSchema
{
    public static LatticeSchema Schema { get; } = IndexSchema.With("Utf8", """
        {
          "Id": 40, "Name": "Named",
          "Fields": [ { "Id": 1, "Name": "Id", "Type": "Int64" }, { "Id": 2, "Name": "Name", "Type": "String", "Comparison": "OrdinalIgnoreCase" } ],
          "PrimaryKey": [1],
          "Indexes": [ { "Id": 1, "Name": "ByName", "Fields": [2] } ]
        },
        {
          "Id": 41, "Name": "Pair",
          "Fields": [
            { "Id": 1, "Name": "Id", "Type": "Int64" },
            { "Id": 2, "Name": "Number", "Type": "Int64", "Nullable": true },
            { "Id": 3, "Name": "Name", "Type": "String", "Nullable": true }
          ],
          "PrimaryKey": [1],
          "Indexes": [ { "Id": 1, "Name": "ByNumberAndName", "Fields": [2, 3] } ]
        },
        {
          "Id": 42, "Name": "Member",
          "Fields": [ { "Id": 1, "Name": "Id", "Type": "Int64" }, { "Id": 2, "Name": "Login", "Type": "String" }, { "Id": 3, "Name": "Region", "Type": "String" } ],
          "PrimaryKey": [1],
          "Indexes": [ { "Id": 1, "Name": "ByLogin", "Fields": [2] }, { "Id": 2, "Name": "ByRegionAndLogin", "Fields": [3, 2] } ]
        },
        {
          "Id": 43, "Name": "Team",
          "Fields": [ { "Id": 1, "Name": "Id", "Type": "Int64" }, { "Id": 2, "Name": "Name", "Type": "String" } ],
          "PrimaryKey": [1],
          "Indexes": [ { "Id": 1, "Name": "ByName", "Fields": [2], "Unique": true } ]
        },
        """);
}
