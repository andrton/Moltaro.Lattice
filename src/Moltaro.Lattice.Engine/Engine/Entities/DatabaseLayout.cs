using Moltaro.Lattice.Schema;
using Moltaro.Lattice.Storage.Ordered;
using Moltaro.Lattice.Storage.Roots;

namespace Moltaro.Lattice.Engine.Entities;

// A persistent store must never be initialized with a schema the engine cannot
// represent. Compile all physical layouts before proposing the catalog. Opening
// consumes them once, after leadership supplies the actual database history.
internal sealed class DatabaseLayout
{
    private readonly Dictionary<LatticeEntityType, RootLayout> _roots = [];
    private readonly Dictionary<LatticeIndex, IndexLayout> _indexes = [];

    public DatabaseLayout(LatticeSchema schema)
    {
        Schema = schema;
        foreach (var type in schema.EntityTypes)
        {
            var root = RootLayout.Compile(type, schema);
            _roots.Add(type, root);
            foreach (var index in type.Indexes)
            {
                _indexes.Add(index, IndexLayout.Compile(index, root));
            }
        }
    }

    public LatticeSchema Schema { get; }

    public RootLayout this[LatticeEntityType type] => _roots[type];

    public IndexLayout this[LatticeIndex index] => _indexes[index];
}
