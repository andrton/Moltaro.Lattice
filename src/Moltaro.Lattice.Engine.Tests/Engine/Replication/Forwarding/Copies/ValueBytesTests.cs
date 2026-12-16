using Moltaro.Lattice.Access;
using Moltaro.Lattice.Access.Batches;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.Schema;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.Copies;

// Every byte of a forwarded String or Binary, at the top level or in an owned value, arrives on both nodes whatever
// the frames its request is cut into, and the request holds arrays of its charged length and the length prefix only:
// bodies end one byte before, at and after the end of the first frame and of the third. The length of the value for a
// body comes from a probe write of the same kind and place, since a body grows by one byte with each byte of the
// value; each write states that its body has the length it aims at.
public sealed class ValueBytesTests
{
    // Bodies that end the first frame and the third, the length prefix of the first frame before them.
    private const int OneFrame = Protocol.MaxDataPayload - sizeof(ulong);

    private const int ThreeFrames = (3 * Protocol.MaxDataPayload) - sizeof(ulong);

    // The length of the value of the write that finds the others.
    private const int Probe = 100_000;

    private static readonly LatticeSchema Schema = LatticeSchema.Compile("""
        {
          "OwnedTypes": [
            {
              "Id": 1, "Name": "Part",
              "Fields": [ { "Id": 1, "Name": "Text", "Type": "String", "Nullable": true }, { "Id": 2, "Name": "Bytes", "Type": "Binary", "Nullable": true } ]
            }
          ],
          "EntityTypes": [
            {
              "Id": 1, "Name": "Item",
              "Fields": [
                { "Id": 1, "Name": "Id", "Type": "Int64" },
                { "Id": 2, "Name": "Text", "Type": "String", "Nullable": true },
                { "Id": 3, "Name": "Bytes", "Type": "Binary", "Nullable": true },
                { "Id": 4, "Name": "Inner", "Type": "Owned", "OwnedType": "Part" }
              ],
              "PrimaryKey": [1]
            }
          ]
        }
        """);

    private static readonly int[] Bodies = [OneFrame - 1, OneFrame, OneFrame + 1, ThreeFrames - 1, ThreeFrames, ThreeFrames + 1];

    private long _body;

    private long _held;

    private long _ids;

    [Theory]
    [InlineData("insert", "Text")]
    [InlineData("insert", "Bytes")]
    [InlineData("insert", "Inner.Text")]
    [InlineData("insert", "Inner.Bytes")]
    [InlineData("replace", "Text")]
    [InlineData("replace", "Bytes")]
    [InlineData("replace", "Inner.Text")]
    [InlineData("replace", "Inner.Bytes")]
    [InlineData("update", "Text")]
    [InlineData("update", "Bytes")]
    [InlineData("update", "Inner.Text")]
    [InlineData("update", "Inner.Bytes")]
    [InlineData("batch", "Text")]
    [InlineData("batch", "Bytes")]
    [InlineData("batch", "Inner.Text")]
    [InlineData("batch", "Inner.Bytes")]
    public async Task Every_byte_of_a_forwarded_value_arrives_with_bodies_at_the_end_of_one_frame_and_of_several_each_one_byte_either_side(
        string kind, string place)
    {
        await using var master = await ReplicationNodes.OpenMasterAsync(Schema);
        await using var child = await ReplicationNodes.OpenChildAsync(master.ListenUri!, new EngineTestInputs
        {
            BeforeChildWriteAdmission = (_, call) =>
            {
                Volatile.Write(ref _body, call.Request.BodyLength);
                Volatile.Write(ref _held, call.Request.HeldBytes);
            },
        });

        var probe = await WriteAsync(master, child, kind, place, Probe);
        foreach (var body in Bodies)
        {
            var length = checked((int)(Probe + body - probe));
            Assert.Equal(body, await WriteAsync(master, child, kind, place, length));
        }
    }

    // Writes a value of the length given at the place through the child, checks every byte of it on both nodes and
    // the arrays of its request, its charged length and the length prefix, and returns the body of the request. The
    // request of a batch refers to the roots the builder exported (HeldInventory.MemberEstimate) and holds the rest.
    private async Task<long> WriteAsync(EngineDatabase master, EngineDatabase child, string kind, string place, int length)
    {
        var items = child.Set("Item");
        var id = ++_ids;
        var value = place.EndsWith("Text", StringComparison.Ordinal) ? (object)Text(length, id) : Bytes(length, id);
        if (kind is "replace" or "update")
        {
            await items.InsertAsync(Record(items.EntityType, id, place: null, value: null)).AsTask().WaitAsync(Bound);
        }

        var referred = 0L;
        LatticeWriteResult written;
        switch (kind)
        {
            case "insert":
                written = await items.InsertAsync(Record(items.EntityType, id, place, value)).AsTask().WaitAsync(Bound);
                break;
            case "replace":
                written = await items.ReplaceAsync(Record(items.EntityType, id, place, value)).AsTask().WaitAsync(Bound);
                break;
            case "update":
                written = await UpdateAsync(items, id, place, value);
                break;
            default:
                // A small insert and then the insert of the value, so that the request refers to two roots.
                LatticeRecord[] members = [Record(items.EntityType, ++_ids, place: null, value: null), Record(items.EntityType, id, place, value)];
                referred = members.Sum(member => MemberEstimate(child, member) - BatchInputCharge.PerMemberBytes);
                var batch = child.CreateWriteBatch();
                foreach (var member in members)
                {
                    batch.Insert(member);
                }

                written = await batch.CommitAsync().AsTask().WaitAsync(Bound);
                break;
        }

        var body = Volatile.Read(ref _body);

        Assert.Equal(written.Position, child.Position);
        ExpectValue(items.Get(id), place, value);
        ExpectValue(master.Set("Item").Get(id), place, value);
        Assert.Equal(sizeof(ulong) + body - referred, Volatile.Read(ref _held));
        return body;
    }

    private static Task<LatticeWriteResult> UpdateAsync(ILatticeSet items, long id, string place, object value)
    {
        var update = items.CreateUpdate(id);
        if (value is string text)
        {
            update.Assign(place, text);
        }
        else
        {
            update.Assign(place, (byte[])value);
        }

        return update.CommitAsync().AsTask().WaitAsync(Bound);
    }

    // A record takes a copy of the owned value it is given, so the owned value is complete before it is given.
    private static LatticeRecord Record(LatticeEntityType item, long id, string? place, object? value)
    {
        var inner = new LatticeOwnedValue(item.GetField("Inner").Declaration.OwnedType!);
        if (place is "Inner.Text" or "Inner.Bytes")
        {
            inner[place["Inner.".Length..]] = value;
        }

        var record = new LatticeRecord(item) { ["Id"] = id, ["Inner"] = inner };
        if (place is "Text" or "Bytes")
        {
            record[place] = value;
        }

        return record;
    }

    private static void ExpectValue(LatticeRecord? record, string place, object value)
    {
        Assert.NotNull(record);
        var stored = place.StartsWith("Inner.", StringComparison.Ordinal)
            ? ((LatticeOwnedValue)record["Inner"]!)[place["Inner.".Length..]]
            : record[place];
        if (value is string text)
        {
            Assert.Equal(text, Assert.IsType<string>(stored));
        }
        else
        {
            Assert.True(((byte[])value).AsSpan().SequenceEqual(Assert.IsType<byte[]>(stored)), $"The bytes of {place} differ.");
        }
    }

    // ASCII text and bytes that differ from one place of the value to the next and from one write to the next.
    private static string Text(int length, long id) => string.Create(length, id, static (chars, seed) =>
    {
        for (var index = 0; index < chars.Length; index++)
        {
            chars[index] = (char)('a' + (int)((index + seed) % 26));
        }
    });

    private static byte[] Bytes(int length, long id)
    {
        var bytes = new byte[length];
        for (var index = 0; index < length; index++)
        {
            bytes[index] = (byte)((index * 31) + id);
        }

        return bytes;
    }
}
