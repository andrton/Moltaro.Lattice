using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Access;

/// <summary>A protected projection of an entity: of the .NET class of its type, or of a record.</summary>
/// <remarks>
/// The source generator implements this interface for a .NET class, and <see cref="LatticeRecordView"/>
/// implements it for a <see cref="LatticeRecord"/>, so that one <c>TryView</c> of an index serves both.
/// </remarks>
/// <typeparam name="TSelf">The view.</typeparam>
/// <typeparam name="TEntity">The .NET class of the entity type, or <see cref="LatticeRecord"/>.</typeparam>
public interface ILatticeEntityView<TSelf, TEntity>
    where TSelf : ILatticeEntityView<TSelf, TEntity>, allows ref struct
    where TEntity : class
{
    /// <summary>The field paths and kinds the view needs, in the order used by the projection.</summary>
    static abstract ReadOnlySpan<LatticeViewField> Fields { get; }

    /// <summary>Projects the protected record with the handles already bound to its schema.</summary>
    /// <param name="record">The record state borrowed for one synchronous viewer.</param>
    /// <param name="fields">The bound handles in the order defined by <see cref="Fields"/>.</param>
    /// <returns>A view valid for the lifetime of the borrowed record.</returns>
    static abstract TSelf Create(LatticeRecordView record, ReadOnlySpan<LatticeField> fields);
}
