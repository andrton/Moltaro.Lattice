using Moltaro.Lattice.Engine.Protection;
using Moltaro.Lattice.Storage.Budgeting;

namespace Moltaro.Lattice.Engine.Tests.Engine.Protection;

// The queue of what a database retired and the items in it, for the tests of the protection that look
// at what is retired and in which order.
internal static class RetiredQueueItems
{
    // The items of the retirement queue in their order, copied out of its ring.
    public static RetiredItem[] ItemsOf(RetiredQueue<RetiredItem> queue)
    {
        var items = new RetiredItem[queue.Count];
        for (var index = 0; index < items.Length; index++)
        {
            items[index] = queue[index];
        }

        return items;
    }
}
