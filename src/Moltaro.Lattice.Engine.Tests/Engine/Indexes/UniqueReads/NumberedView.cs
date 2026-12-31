using Moltaro.Lattice.Access;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.UniqueReads;

[LatticeView(typeof(UniqueSchema.Numbered))]
internal readonly ref partial struct NumberedView;
