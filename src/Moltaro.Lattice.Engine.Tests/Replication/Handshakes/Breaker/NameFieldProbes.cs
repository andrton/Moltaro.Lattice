using System.Buffers;
using Moltaro.Lattice.Engine.Tests.Engine;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Silence;
using Moltaro.Lattice.Replication;

namespace Moltaro.Lattice.Engine.Tests.Replication.Handshakes.Breaker;

// Probes of the breaker against breaker target 2 of docs/work/epic-1/sprints/s33h.md: every byte value at every
// place of the field of the name, the length byte from 0 to 255 among them, is read from a Hello or a HelloReply as
// the name it holds, or refused as malformed, or refused by the rule; nothing outside the rule is accepted by a
// master or a child, an accepted field is the one form of its name, and nothing else is thrown.
public sealed class NameFieldProbes
{
    public static TheoryData<string> Names => [TestOptions.DatabaseName, "a", DatabaseNames.Longest('a'), DatabaseNames.LongestOfEveryKind];

    [Theory]
    [MemberData(nameof(Names))]
    public void Every_byte_at_every_place_of_the_name_of_a_childs_Hello_is_read_or_refused_by_the_master_as_the_rule_says(string name)
    {
        var master = HelloCheck.Of(Guid.NewGuid(), 1, PieceSchema.Schema.Fingerprint, LatticeRoleEnum.Master, 0, name, LeadershipLine.Empty);
        var child = HelloCheck.Of(Guid.Empty, 0, default, LatticeRoleEnum.Child, 1000, name, LeadershipLine.Empty);

        foreach (var (field, read) in Mutations(child))
        {
            if (read is not { } peer)
            {
                continue;
            }

            Assert.Equal(child with { DatabaseName = peer.DatabaseName }, peer);
            var refusal = HelloCheck.RefusalOfChild(master, peer, out var otherName);
            if (DatabaseNames.InTheRule(peer.DatabaseName))
            {
                Assert.Equal(DatabaseNames.Field(peer.DatabaseName), field);
                Assert.Equal(peer.DatabaseName != name, otherName);
                Assert.Null(refusal);
            }
            else
            {
                Assert.Equal(RefuseReasonEnum.Format, refusal);
                Assert.False(otherName);
            }
        }
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void Every_byte_at_every_place_of_the_name_of_a_HelloReply_is_read_or_refused_by_the_child_as_the_rule_says(string name)
    {
        var master = HelloCheck.Of(Guid.NewGuid(), 1, PieceSchema.Schema.Fingerprint, LatticeRoleEnum.Master, 1000, name, LeadershipLine.Empty);
        var child = HelloCheck.Of(Guid.Empty, 0, default, LatticeRoleEnum.Child, 1000, name, LeadershipLine.Empty);

        foreach (var (field, read) in Mutations(master))
        {
            if (read is not { } reply)
            {
                continue;
            }

            Assert.Equal(master with { DatabaseName = reply.DatabaseName }, reply);
            var refusal = HelloCheck.RefusalOfMaster(child, reply);
            if (DatabaseNames.InTheRule(reply.DatabaseName))
            {
                Assert.Equal(DatabaseNames.Field(reply.DatabaseName), field);
                Assert.Null(refusal);
            }
            else
            {
                Assert.NotNull(refusal);
            }
        }
    }

    // Names drawn at random within the rule, of every length, cross a Hello unchanged.
    [Fact]
    public void Every_name_within_the_rule_crosses_a_Hello_unchanged()
    {
        const string first = "abcdefghijklmnopqrstuvwxyz";
        const string rest = first + "0123456789-_";
        var random = new Random(33);

        for (var draw = 0; draw < 20_000; draw++)
        {
            var length = 1 + (draw % 63);
            var name = first[random.Next(first.Length)] + string.Concat(Enumerable.Range(1, length - 1).Select(_ => rest[random.Next(rest.Length)]));
            Assert.True(DatabaseNames.InTheRule(name));
            var hello = HelloCheck.Of(Guid.Empty, 0, default, LatticeRoleEnum.Child, 1000, name, LeadershipLine.Empty);
            var output = new ArrayBufferWriter<byte>();

            FrameCodec.WriteHelloBody(output, hello);

            Assert.Equal(hello, FrameCodec.ReadHelloBody(new ReadOnlySequence<byte>(output.WrittenMemory)));
            Assert.Equal(DatabaseNames.Field(name), output.WrittenSpan[HelloName.Offset..].ToArray());
        }
    }

    // The body of the Hello given with each byte value at each place of its field of the name, and what the codec read
    // from it: null when it refused the body as malformed, which is the only exception it may throw.
    private static IEnumerable<(byte[] Field, HelloBody? Read)> Mutations(HelloBody hello)
    {
        var output = new ArrayBufferWriter<byte>();
        FrameCodec.WriteHelloBody(output, hello);
        var payload = output.WrittenSpan.ToArray();

        for (var place = 0; place < DatabaseNames.FieldSize; place++)
        {
            for (var value = 0; value <= byte.MaxValue; value++)
            {
                var body = payload.ToArray();
                body[HelloName.Offset + place] = (byte)value;
                HelloBody? read;
                try
                {
                    read = FrameCodec.ReadHelloBody(new ReadOnlySequence<byte>(body));
                }
                catch (LatticeException exception) when (exception.Error == LatticeErrorEnum.ValidationFailed)
                {
                    read = null;
                }

                yield return (body[HelloName.Offset..], read);
            }
        }
    }
}
