using Moltaro.Lattice.Engine.Entities;
using Moltaro.Lattice.Replication.Load;

namespace Moltaro.Lattice.Engine.Child.Loading;

// The primary key of a root image that BlockImport has checked, as the table hashes it here.
internal static class ReceivedKey
{
    public static EntityKey Of(EntityTable table, BlockImport import, in ReceivedRoot received)
    {
        switch (table.Keys.KeyKind)
        {
            case KeyKindEnum.Text:
                return table.Keys.KeyOfText(import.TextKey(received, table.Keys.Field));
            case KeyKindEnum.Composite:
                var fields = table.EntityType.PrimaryKey;
                var parts = new LatticeKeyPart[fields.Count];
                for (var index = 0; index < fields.Count; index++)
                {
                    parts[index] = import.KeyPart(received, fields[index]);
                }

                var value = PrimaryKey.FromOwned(parts);
                return EntityKey.OfComposite(value, table.Keys.HashOf(value));
            default:
                return table.Keys.ReadFixedKey(import.FixedKeyBytes(received));
        }
    }
}
