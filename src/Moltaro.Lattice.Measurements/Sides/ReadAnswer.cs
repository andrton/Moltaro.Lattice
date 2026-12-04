using Moltaro.Lattice.Access;

namespace Moltaro.Lattice.Measurements.Sides;

// What a side answered to one read, in a form that compares across sides: how many entities it returned
// and their content. For a read that returns records, Content is the digest of those records in the order
// returned (RecordDigest), so an equal answer is the same records with the same values in the same order;
// for a read through a view, Count is 1 when the entity was found and Content the values the view read.
internal readonly record struct ReadAnswer(int Count, string Content)
{
    // The answer of a read that returned the records given, in their order.
    public static ReadAnswer Of(IReadOnlyList<LatticeRecord> records) => new(records.Count, ReferenceFixture.Digest(records));

    // The answer of a read through a view: the values it read, or nothing when no entity has the key.
    public static ReadAnswer OfView(string? content) => content is null ? new(0, "") : new(1, content);

    // What a view of a user reads, the same text on every side: the Login, the Region and the first of
    // the Groups.
    public static string ViewContent(string login, string region, long firstGroup) =>
        FormattableString.Invariant($"{login}|{region}|{firstGroup}");
}
