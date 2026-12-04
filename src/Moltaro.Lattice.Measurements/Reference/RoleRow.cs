namespace Moltaro.Lattice.Measurements.Reference;

// A role of the reference: its Name, and the Permissions, distinct, each shared from the pool, in an
// array of exactly their count.
internal struct RoleRow<TText>
    where TText : class
{
    public long Id;

    public TText Name;

    public TText[] Permissions;
}
