using Moltaro.Lattice.Access;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.TestSupport.PartialUpdates;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reloading.Breaker;

[LatticeView(typeof(UpdateItem))]
[LatticeViewField(nameof(UpdateItem.Data), LatticeFieldTypeEnum.Binary)]
[LatticeViewField("Home.Data", LatticeFieldTypeEnum.Binary)]
internal readonly ref partial struct ItemView;
