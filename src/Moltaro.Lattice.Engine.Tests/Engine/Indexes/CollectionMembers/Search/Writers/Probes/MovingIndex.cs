using Moltaro.Lattice.TestSupport.Indexes.EveryType;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.CollectionMembers.Search.Writers.Probes;

// An index of MovingSchema, its place among them, and the keys an entity has in it, one for each member, equal ones included.
internal sealed record MovingIndex(int Place, EveryIndex Index, Func<MovingEntity, IEnumerable<object?[]>> KeysOf);
