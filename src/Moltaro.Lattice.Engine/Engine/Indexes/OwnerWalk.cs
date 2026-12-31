using Moltaro.Lattice.Storage;
using Moltaro.Lattice.Storage.Ordered;

namespace Moltaro.Lattice.Engine.Indexes;

// The entries of one full key of a unique index, for one look at its owner inside the protection of reads
// (docs/design/ordered-index.md, "The read by the full key of a unique index"). It goes on to the next leaf only where that
// leaf may hold an entry of the key, and says whether it did: two leaves are not the state of the tree at one moment.
// A step of a search walks with IndexWalk, which never needs to know that.
internal ref struct OwnerWalk
{
    private readonly SecondaryIndex _index;

    // The edge after every entry of the key.
    private readonly SearchKey _end;

    private TreePlace _place;

    // The key stands before every entry it equals.
    public OwnerWalk(SecondaryIndex index, in SearchKey key)
    {
        _index = index;
        _end = key.At(SearchKey.AfterEvery);
        _place = index.Tree.Seek(key, SeekSideEnum.AtOrAfter);
    }

    // Whether the walk has read more than one leaf.
    public bool HasCrossed { get; private set; }

    // The identity of the next entry of the key.
    public bool TryNext(out RootHandle identity)
    {
        while (!_place.IsEmpty)
        {
            if (_place.HasEntry)
            {
                var entry = _place.Entry;

                if (!IsOfKey(entry))
                {
                    break;
                }

                identity = IndexLayout.IdentityOf(entry);
                _place = _place.At(_place.Place + 1);

                return true;
            }

            // The fence is a copy of an entry, so it can lie among the entries of the key.
            if (!_place.HasFence || !IsOfKey(_place.Fence))
            {
                break;
            }

            HasCrossed = true;

            // The switch of the tests, between two leaves.
            _index.Epochs.OfferReadSwitch(default);
            _place = _index.Tree.Seek(_place.Fence, SeekSideEnum.AtOrAfter);
        }

        identity = default;

        return false;
    }

    // Whether the entry, which lies at or after the start of the walk, is of the key.
    private readonly bool IsOfKey(ReadOnlySpan<byte> entry) => _index.Order.Compare(_end, entry) > 0;
}
