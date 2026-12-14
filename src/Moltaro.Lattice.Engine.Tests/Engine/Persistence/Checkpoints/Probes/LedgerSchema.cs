using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Checkpoints.Probes;

// Two entity types for the probes of the checkpoint: Account, keyed by a String compared without case,
// with a unique index on a nullable Email compared without case and a Note of any length; Entry, keyed
// by an Int64, with an index on a nullable Owner.
internal static class LedgerSchema
{
    public static LatticeSchema Schema { get; } = LatticeSchema.Compile($$"""
        {
          "StringEncoding": "Utf8",
          "EntityTypes": [
            {
              "Id": 1, "Name": "Account", "ClrType": "{{typeof(Account).FullName}}",
              "Fields": [
                { "Id": 1, "Name": "Id", "Type": "String", "Comparison": "OrdinalIgnoreCase" },
                { "Id": 2, "Name": "Email", "Type": "String", "Comparison": "OrdinalIgnoreCase", "Nullable": true },
                { "Id": 3, "Name": "Note", "Type": "String" }
              ],
              "PrimaryKey": [1],
              "Indexes": [ { "Id": 1, "Name": "ByEmail", "Fields": [2], "Unique": true } ]
            },
            {
              "Id": 2, "Name": "Entry", "ClrType": "{{typeof(Entry).FullName}}",
              "Fields": [
                { "Id": 1, "Name": "Id", "Type": "Int64" },
                { "Id": 2, "Name": "Owner", "Type": "String", "Nullable": true },
                { "Id": 3, "Name": "Amount", "Type": "Int32" }
              ],
              "PrimaryKey": [1],
              "Indexes": [ { "Id": 1, "Name": "ByOwner", "Fields": [2] } ]
            }
          ]
        }
        """);

    public sealed class Account
    {
        public string Id { get; set; } = "";

        public string? Email { get; set; }

        public string Note { get; set; } = "";
    }

    public sealed class Entry
    {
        public long Id { get; set; }

        public string? Owner { get; set; }

        public int Amount { get; set; }
    }
}
