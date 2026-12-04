namespace Moltaro.Lattice.Measurements.Reference;

// A user of the reference: its fields, the Region shared from the pool, the Groups as the identities of
// the groups in an array of exactly their count.
internal struct UserRow<TText>
    where TText : class
{
    public long Id;

    public TText Login;

    public TText Email;

    public TText DisplayName;

    public TText Region;

    public long[] Groups;

    public bool IsActive;
}
