namespace Moltaro.Lattice.Tests.Indexes.BeginsWith.Probes;

// A part of an index over pages: its path in the schema, whether it is a text or a number, and how its texts are compared.
internal sealed record PagePart(string Path, bool IsText, bool IgnoresCase)
{
    // A null comes after every value and is equal to a null.
    public int Compare(object? left, object? right) => (left, right) switch
    {
        (null, null) => 0,
        (null, _) => 1,
        (_, null) => -1,
        (Spelling first, Spelling second) => first.Compare(second, IgnoresCase),
        (int first, int second) => first.CompareTo(second),
        _ => throw new ArgumentException($"The part {Path} has no values such as {left} and {right}."),
    };
}
