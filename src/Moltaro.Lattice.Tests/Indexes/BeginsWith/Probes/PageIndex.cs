namespace Moltaro.Lattice.Tests.Indexes.BeginsWith.Probes;

// An index over pages, and the keys a page has in it: one, or one for each member.
internal sealed record PageIndex(string Name, PagePart[] Parts, Func<Page, IEnumerable<object?[]>> KeysOf)
{
    public int Compare(object?[] left, object?[] right)
    {
        for (var place = 0; place < Parts.Length; place++)
        {
            if (Parts[place].Compare(left[place], right[place]) is var order and not 0)
            {
                return order;
            }
        }

        return 0;
    }

    public string Declared(int id) =>
        $$"""{ "Id": {{id}}, "Name": "{{Name}}", "Fields": [ {{string.Join(", ", Parts.Select(part => part.Path))}} ] }""";
}
