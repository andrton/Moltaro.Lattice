using Moltaro.Lattice.Access;
using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reloading;

[LatticeView(typeof(ReloadSchema.Entry))]
[LatticeViewField(nameof(ReloadSchema.Entry.Data), LatticeFieldTypeEnum.Binary)]
internal readonly ref partial struct EntryView;
