namespace Moltaro.Lattice.Engine.Entities;

// What one delete can take from one index over members (DeleteDemand): the most members an entity has in its collection, and
// the most levels of the tree, whose nodes each remove of an entry can retire.
internal record struct MemberDemand
{
    public int Members;

    public int Levels;
}
