namespace Moltaro.Lattice.Tests.Indexes.CollectionMembers.Declaration;

// The schema of ValueSchema with one of its indexes declared as a test writes it. Its User has collections of every kind, as
// fields of its own, inside its owned values Home and Work, and inside one another.
internal static class MemberIndex
{
    public const string Name = "ByHomeCity";

    public const string Declared = "'Name': 'ByHomeCity', 'Fields': [ [2, 1] ] }";

    public static string With(string fields, bool unique = false) =>
        $"'Name': '{Name}', 'Fields': {fields}{(unique ? ", 'Unique': true" : "")} }}";

    public static LatticeSchema Compile(string fields) => LatticeSchema.Compile(Descriptor.With(ValueSchema.Json, Declared, With(fields)));

    public static IReadOnlyList<LatticeIndexPart> PartsOf(LatticeSchema schema)
    {
        Assert.True(ValueSchema.User(schema).TryGetIndex(Name, out var index));

        return index.Parts;
    }
}
