using Moltaro.Lattice.Access;
using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Engine.Sets;

// Calls the viewer of an application with its view of the entity found, for a read by primary key and for one by the full
// key of a unique index. The fields of the view are bound before the protection of reads (SetOperations.BindView).
internal static class ViewerCall<TEntity>
    where TEntity : class
{
    public static TResult Run<TView, TResult>(scoped LatticeRecordView record, (LatticeField[] Fields, LatticeViewFunc<TView, TResult> Viewer) call)
        where TView : ILatticeEntityView<TView, TEntity>, allows ref struct =>
        call.Viewer(TView.Create(record, call.Fields));

    public static TResult RunWithState<TView, TState, TResult>(scoped LatticeRecordView record,
        (LatticeField[] Fields, TState State, LatticeViewFunc<TView, TState, TResult> Viewer) call)
        where TView : ILatticeEntityView<TView, TEntity>, allows ref struct =>
        call.Viewer(TView.Create(record, call.Fields), call.State);
}
