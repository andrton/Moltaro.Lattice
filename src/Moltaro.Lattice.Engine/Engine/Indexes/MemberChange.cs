using Moltaro.Lattice.Storage.Budgeting;

namespace Moltaro.Lattice.Engine.Indexes;

// What a change of an entity does to one index over the members of a collection (SecondaryIndex.ChangeOfMembers): the
// members of its new root whose keys come into the index, and those of the root it replaces or deletes whose keys go. Each
// is named by its ordinal, one for each different key, in the order of the index. Charged to the budget until Release.
internal struct MemberChange
{
    private readonly int[]? _came;

    private readonly int[]? _went;

    public MemberChange(int[] came, int inserts, int[] went, int removes)
    {
        _came = came;
        _went = went;
        Inserts = inserts;
        Removes = removes;
    }

    public int Inserts { get; }

    public int Removes { get; }

    public readonly ReadOnlySpan<int> Came => _came.AsSpan(0, Inserts);

    public readonly ReadOnlySpan<int> Went => _went.AsSpan(0, Removes);

    public void Release(MemoryBudget budget)
    {
        budget.Release(_came ?? []);
        budget.Release(_went ?? []);
        this = default;
    }

    public readonly void ReportHeld(List<HeldArray> held)
    {
        if (_came is { Length: not 0 })
        {
            held.Add(new HeldArray(nameof(MemberChange), typeof(int), _came.Length));
        }

        if (_went is { Length: not 0 })
        {
            held.Add(new HeldArray(nameof(MemberChange), typeof(int), _went.Length));
        }
    }
}
