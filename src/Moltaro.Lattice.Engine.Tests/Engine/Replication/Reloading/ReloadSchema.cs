using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reloading;

// The database of the tests of a reload: a fixed number of entries, all written again by one batch in each round, so that a
// load holds entries of one round and what a read returns says of which load it is. Every value of an entry follows from its
// key and its round, and its values lie in the root, in a block of its own and in a chunk. A note is what a test writes
// beside the rounds.
internal static class ReloadSchema
{
    public const int Entries = 40;

    // More than a block of its own holds, so that the value lies in a chunk.
    public const int SmallData = 313 * 16;

    private const int TextLength = 300;

    public static LatticeSchema Schema { get; } = Compile("");

    // The same with the entity types given, whose IDs begin at 3.
    public static LatticeSchema With(string entityTypes) => Compile(", " + entityTypes);

    private static LatticeSchema Compile(string others) => LatticeSchema.Compile($$"""
        {
          "EntityTypes": [
            {
              "Id": 1, "Name": "Entry", "ClrType": "{{typeof(Entry).FullName}}",
              "Fields": [
                { "Id": 1, "Name": "Id", "Type": "Int64" },
                { "Id": 2, "Name": "Round", "Type": "Int64" },
                { "Id": 3, "Name": "Login", "Type": "String" },
                { "Id": 4, "Name": "Area", "Type": "String" },
                { "Id": 5, "Name": "Text", "Type": "String" },
                { "Id": 6, "Name": "Data", "Type": "Binary" }
              ],
              "PrimaryKey": [1],
              "Indexes": [
                { "Id": 1, "Name": "ByLogin", "Fields": [3], "Unique": true },
                { "Id": 2, "Name": "ByArea", "Fields": [4, 2] }
              ]
            },
            {
              "Id": 2, "Name": "Note", "ClrType": "{{typeof(Note).FullName}}",
              "Fields": [
                { "Id": 1, "Name": "Id", "Type": "Int64" },
                { "Id": 2, "Name": "Text", "Type": "String" }
              ],
              "PrimaryKey": [1]
            }{{others}}
          ]
        }
        """);

    // The one area of every entry.
    public const string Area = "all";

    public static string LoginOf(long id) => string.Create(CultureInfo.InvariantCulture, $"login {id:D4}");

    public static Entry EntryOf(long id, long round, int data = SmallData) => new()
    {
        Id = id,
        Round = round,
        Login = LoginOf(id),
        Area = Area,
        Text = TextOf(id, round),
        Data = DataOf(id, round, data),
    };

    // Every entry of the round, in one write.
    public static async Task<LatticePosition> WriteRoundAsync(EngineDatabase node, long round, int data = SmallData)
    {
        var batch = node.CreateWriteBatch();
        for (var id = 1; id <= Entries; id++)
        {
            batch.Upsert(EntryOf(id, round, data));
        }

        return (await batch.CommitAsync().AsTask().WaitAsync(TestWait.Bound)).Position;
    }

    // A refusal of the set comes through the task as well.
    public static async Task<LatticeWriteResult> WriteNoteAsync(EngineDatabase node, long id, CancellationToken token = default) =>
        await node.Set<Note>().InsertAsync(new Note { Id = id, Text = "note" }, token);

    public static Task<long[]> NotesOfAsync(EngineDatabase node) =>
        OwnThread.Run(() => node.Set<Note>().Enumerate().Select(note => note.Id).Order().ToArray()).WaitAsync(TestWait.Bound);

    // The child holds the notes of its master, which this returns, at one position of both. A write that comes to the master
    // meanwhile reaches the child later, so a comparison during which the master moved says nothing and begins again. No
    // read shows a write before its position (docs/design/arena-protocol.md, "What a read sees"), so the position read last
    // covers every note found. The wait given ends once the child is where its master is.
    public static async Task<long[]> ExpectSameNotesAsync(EngineDatabase master, EngineDatabase child, Func<Task> follows, Func<string> describe)
    {
        var waited = Stopwatch.StartNew();
        while (true)
        {
            var position = master.Position;
            await follows();
            var ofMaster = await NotesOfAsync(master);
            var ofChild = await NotesOfAsync(child);
            var after = master.Position;
            if (after == position && ofMaster.SequenceEqual(ofChild))
            {
                return ofMaster;
            }

            if (after == position || waited.Elapsed > TestWait.Bound)
            {
                Assert.Fail($"The master was at {position} before the notes were read and at {after} after, and holds {string.Join(", ", ofMaster)}, the child {string.Join(", ", ofChild)}: {describe()}.");
            }
        }
    }

    // The round of an entry that a read returned, of either form, after a check that every value is of that round.
    public static long RoundOf(object entity) => entity switch
    {
        Entry entry => Checked(entry.Id, entry.Round, entry.Login, entry.Text, entry.Data, entry.Data.Length),
        LatticeRecord record => Checked(record.Get<long>("Id"), record.Get<long>("Round"), record.Get<string>("Login"), record.Get<string>("Text"),
            record.Get<byte[]>("Data"), record.Get<byte[]>("Data")!.Length),
        _ => throw new ArgumentOutOfRangeException(nameof(entity), entity, "It is no entry."),
    };

    public static long IdOf(object entity) => entity is Entry entry ? entry.Id : ((LatticeRecord)entity).Get<long>("Id");

    // The same for a view, which gives its data in parts; a test gives the first of them.
    public static long Checked(long id, long round, string? login, string? text, ReadOnlySpan<byte> data, int length)
    {
        Assert.Equal(LoginOf(id), login);
        Assert.True(text == TextOf(id, round), $"The text of the entry {id} is not that of its round {round}.");
        Assert.True(length > 0 && data.SequenceEqual(DataOf(id, round, length).AsSpan(0, data.Length)), $"The data of the entry {id} are not those of its round {round}.");

        return round;
    }

    private static string TextOf(long id, long round) =>
        string.Concat(Enumerable.Repeat(string.Create(CultureInfo.InvariantCulture, $"{id:D4}:{round:D10}|"), (TextLength / 16) + 1))[..TextLength];

    // Groups of 16 bytes, each the key and the round.
    private static byte[] DataOf(long id, long round, int length)
    {
        var data = new byte[length];
        for (var start = 0; start < length; start += 16)
        {
            BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(start), id);
            BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(start + 8), round);
        }

        return data;
    }

    public sealed class Entry
    {
        public long Id { get; set; }

        public long Round { get; set; }

        public string Login { get; set; } = "";

        public string Area { get; set; } = "";

        public string Text { get; set; } = "";

        public byte[] Data { get; set; } = [];
    }

    public sealed class Note
    {
        public long Id { get; set; }

        public string Text { get; set; } = "";
    }
}
