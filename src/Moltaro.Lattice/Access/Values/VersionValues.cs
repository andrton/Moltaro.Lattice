using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Access.Values;

// The version field of an entity type, whose value the database owns (LatticeEntityType.Version): what a root
// stores for it, what a replace or a delete given the entity expects of the state it finds, and what a read
// fills it with.
internal static class VersionValues
{
    private static readonly object UnsetInt64 = 0L;

    // What every root of the entity type stores for the version, whatever the write was given, so that the root
    // of an insert or an upsert does not depend on it: null for a nullable field, else 0 or the empty text. No
    // read returns it: a read fills the version of the state it read.
    public static object? Unset(LatticeField version)
    {
        if (version.Declaration.IsNullable)
        {
            return null;
        }

        return version.Declaration.Type == LatticeFieldTypeEnum.Int64 ? UnsetInt64 : "";
    }

    // From the version a replace or a delete was given: the Int64 version, 0 for null; the revision a String
    // version spells, the default revision for null, and for any other text a revision of sequence 0 made of
    // its hash, so that the fingerprint of the write covers the text given. No state has the version 0 or a
    // revision of sequence 0, so an unset version and text the database did not write never match.
    public static ExpectedState Expected(LatticeField version, object? given)
    {
        if (version.Declaration.Type == LatticeFieldTypeEnum.Int64)
        {
            return ExpectedState.OfInt64Version(given is long number ? number : 0);
        }

        if (given is not string text)
        {
            return ExpectedState.Of(default);
        }

        return ExpectedState.Of(LatticeRevision.TryParse(text, out var revision) ? revision : new LatticeRevision(HashOf(text), 0));
    }

    // The first eight bytes of the SHA-256 of the UTF-8 text: the same in every process, as a fingerprint
    // that a Durable store keeps must be.
    private static ulong HashOf(string text)
    {
        Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(Encoding.UTF8.GetBytes(text), digest);

        return BinaryPrimitives.ReadUInt64LittleEndian(digest);
    }

    // The version of the state, as a record holds it: the Int64 version, boxed, or the text of the revision.
    public static object ValueOf(LatticeField version, in RevisionParts state) =>
        version.Declaration.Type == LatticeFieldTypeEnum.Int64 ? state.Int64Version : state.Revision.ToString();
}
