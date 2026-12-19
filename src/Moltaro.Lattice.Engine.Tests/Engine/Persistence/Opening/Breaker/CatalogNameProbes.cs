using System.Security.Cryptography;
using Moltaro.Lattice.Engine.Persistence;
using Moltaro.Lattice.TestSupport.Persistence;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Opening.Breaker;

// Probes of the breaker against breaker target 2 of docs/work/epic-1/sprints/s33h.md, on the stored catalog: a
// catalog whose digest is valid, with every byte value at every place of its field of the name, opens only when the
// field is the one form of the name of the master, is refused for another name only when it holds a name within
// the rule, and is unreadable otherwise; nothing else is thrown.
public sealed class CatalogNameProbes
{
    public static TheoryData<string> Names => [TestOptions.DatabaseName, "a", DatabaseNames.Longest('a'), DatabaseNames.LongestOfEveryKind];

    [Theory]
    [MemberData(nameof(Names))]
    public void Every_byte_at_every_place_of_the_stored_name_opens_refuses_or_is_unreadable_as_the_rule_says(string name)
    {
        var candidate = new DurableCatalog(PieceSchema.Schema, name);
        var catalog = candidate.Bytes.ToArray();
        var digest = SHA256.HashSizeInBytes;

        for (var place = 0; place < DatabaseNames.FieldSize; place++)
        {
            for (var value = 0; value <= byte.MaxValue; value++)
            {
                var crafted = catalog.ToArray();
                crafted[DurableNaming.NameOffset + place] = (byte)value;
                SHA256.HashData(crafted.AsSpan(0, crafted.Length - digest), crafted.AsSpan(crafted.Length - digest));
                var field = DurableNaming.NameFieldOf(crafted);
                var stored = StoredName(field);

                foreach (var given in new[] { candidate, null })
                {
                    LatticeException? failure = null;
                    try
                    {
                        DurableCatalog.Read(crafted, given, name);
                    }
                    catch (LatticeException exception)
                    {
                        failure = exception;
                    }

                    if (stored == name)
                    {
                        Assert.Null(failure);
                    }
                    else if (stored is not null)
                    {
                        Assert.Equal(LatticeErrorEnum.InvalidConfiguration, failure?.Error);
                        DatabaseNames.ExpectBoth(failure!.Message, stored, name);
                    }
                    else
                    {
                        Assert.Equal(LatticeErrorEnum.Unavailable, failure?.Error);
                    }
                }
            }
        }
    }

    // The name the field holds when it is the one form of a name within the rule, null otherwise; read apart from the
    // engine.
    private static string? StoredName(byte[] field)
    {
        var length = field[0];
        if (length is 0 or > 63 || field.AsSpan(1 + length).ContainsAnyExcept((byte)0))
        {
            return null;
        }

        var name = new string([.. field.AsSpan(1, length).ToArray().Select(value => (char)value)]);
        return DatabaseNames.InTheRule(name) && DatabaseNames.Field(name).SequenceEqual(field) ? name : null;
    }
}
