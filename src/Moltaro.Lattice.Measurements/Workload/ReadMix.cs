namespace Moltaro.Lattice.Measurements.Workload;

// The read mix of the reference fixture (docs/design/milestone-1-engine-contract.md, "Reproducible first
// fixture"), as a deterministic sequence from a seed: 80% reads by identifier, of which a fixed 5% name a
// missing key, 15% exact lookups of a declared index and 5% leading-key or range lookups with Limit 20;
// within every class 80% of the reads address User, 10% Setting, 5% Group and 5% Role. The 5% of missing
// keys are 5% of the reads by identifier, which is how the fixture's text reads, so 4% of all reads.
//
// The proportions are exact in every block of BlockLength reads, so that a run of any whole number of
// blocks has them exactly and a short sample has them nearly: a block holds 1,600 reads by identifier,
// 80 of them of a missing key, 300 exact lookups and 100 range lookups, each class split by the type mix,
// in an order the seed shuffles. The keys and values are drawn from the seed within the fixture's own
// value sets, so a key that is not missing names an entity of the fixture and every exact lookup finds
// at least one.
//
// The indexes each class uses:
// - Identifier: the primary key of every type; a missing key is an identity past the last of its type,
//   or for a setting a key of the same format past the last one.
// - ExactIndex: User ByLogin and ByEmail, half each; Group ByName; Role ByName; Setting
//   BySectionAndName with both fields.
// - Range: User ByRegionAndLogin by Region from a Login; Setting BySectionAndName by Section; Group
//   ByName and Role ByName from a Name.
//
// Every read goes through a record by name (ILatticeSet by the name of its entity type), not through an
// entity class: both are equal ways to the same data, and a record needs no class for any of the four
// types. A small read returns owned values: a record, or a list of records. The reads through protected
// views are not part of the mix; Views gives their stream.
internal static class ReadMix
{
    // The reads of one block, in which every proportion of the mix is exact.
    public const int BlockLength = 2_000;

    // The Limit of a range read.
    public const int RangeLimit = 20;

    // The read mix from the seed: an endless sequence, block after block; the same sequence for the same
    // seed on every run.
    public static IEnumerable<ReadRequest> Generate(ulong seed) =>
        throw new NotSupportedException("The read mix is not built yet.");

    // The stream of reads through protected views from the seed: an endless sequence of reads of users
    // by an identifier that exists, each viewing the Login, the Region and the first of the Groups; the
    // same sequence for the same seed on every run.
    public static IEnumerable<ReadRequest> Views(ulong seed) =>
        throw new NotSupportedException("The stream of views is not built yet.");
}
