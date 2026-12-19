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

    // From the version a replace or a delete was given: the Int64 version, 0 for null, or the revision a String
    // version spells, the default revision for any other text. No state has the version 0, or the default
    // revision, whose sequence is 0, so an unset version and text the database did not write never match.
    public static ExpectedState Expected(LatticeField version, object? given)
    {
        if (version.Declaration.Type == LatticeFieldTypeEnum.Int64)
        {
            return ExpectedState.OfInt64Version(given is long number ? number : 0);
        }

        return ExpectedState.Of(given is string text && LatticeRevision.TryParse(text, out var revision) ? revision : default);
    }

    // The version of the state, as a record holds it: the Int64 version, boxed, or the text of the revision.
    public static object ValueOf(LatticeField version, in RevisionParts state) =>
        version.Declaration.Type == LatticeFieldTypeEnum.Int64 ? state.Int64Version : state.Revision.ToString();
}
