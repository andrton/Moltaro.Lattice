namespace Moltaro.Lattice.Measurements.Reference;

// How the optimized managed reference holds its text. The memory gate is judged against both: the engine
// passes only when it holds the fixture in at most 75% of each.
internal enum TextVariantEnum
{
    // A .NET string, compared ordinally.
    String,

    // A byte array of UTF-8, compared by an ordinal comparison of its bytes.
    Utf8,
}
