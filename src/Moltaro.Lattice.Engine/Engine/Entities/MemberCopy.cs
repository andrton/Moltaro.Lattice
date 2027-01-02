using Moltaro.Lattice.Storage;
using Moltaro.Lattice.Storage.Roots;

namespace Moltaro.Lattice.Engine.Entities;

// The copy given, for a search through an index over the members of a collection. It asks the copy given whether it accepts
// a root, with conditions or without.
internal struct MemberCopy<TCopy, TResult>(TCopy copy) : IRootCopy<TResult>, IHasConditions, IOverMembers
    where TCopy : struct, IRootCopy<TResult>
    where TResult : class
{
    public TCopy Copied = copy;

    public readonly bool Accepts(in RootReader reader, RootHandle identity, ref int passed) => Copied.Accepts(reader, identity, ref passed);

    public void Copy(in RootReader reader, in RevisionParts state) => Copied.Copy(reader, state);

    public TResult Build() => Copied.Build();

    public void Return() => Copied.Return();
}
