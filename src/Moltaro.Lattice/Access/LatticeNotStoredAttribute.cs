namespace Moltaro.Lattice.Access;

/// <summary>
/// Marks a settable property of an entity class, or of the class of an owned type, that has no
/// field in the schema: the database never reads or writes it.
/// </summary>
/// <remarks>
/// <para>
/// The schema is the only source of stored fields. A class binds only when each of its public
/// properties with a set accessor (<c>set</c> or <c>init</c>) either has a field of its name or
/// carries this mark, so that a whole-object write never drops a value quietly. A get-only
/// property needs no mark. An object a read returns has, in a marked property, the value its
/// constructor gives it.
/// </para>
/// <para>
/// The mark is read once, when the class binds, see <see cref="ILatticeDatabase.Set{TEntity}"/>.
/// A mark on a property that has a field is refused there with
/// <see cref="LatticeErrorEnum.BindingFailed"/>. A view generated for the class
/// (<see cref="LatticeViewAttribute"/>) without a schema file has no member for a marked
/// property. A view generated from a schema file has a member for each field the file declares:
/// when the file declares a field for a marked property and the database's schema has none, the
/// view is refused at its first binding with <see cref="LatticeErrorEnum.BindingFailed"/>.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// public sealed class User
/// {
///     public long Id { get; set; }
///     public string Name { get; set; } = "";
///
///     [LatticeNotStored]
///     public bool IsSelected { get; set; }
/// }
/// </code>
/// </example>
[AttributeUsage(AttributeTargets.Property)]
public sealed class LatticeNotStoredAttribute : Attribute;
