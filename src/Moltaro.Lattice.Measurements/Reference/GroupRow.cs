namespace Moltaro.Lattice.Measurements.Reference;

// A group of the reference: its Name, and the Roles as the identities of the roles in an array of exactly
// their count.
internal struct GroupRow<TText>
    where TText : class
{
    public long Id;

    public TText Name;

    public long[] Roles;
}
