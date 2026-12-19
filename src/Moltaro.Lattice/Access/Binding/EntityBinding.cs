using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using Moltaro.Lattice.Access.Values;
using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Access.Binding;

// The link between a .NET class and its entity type. The class is bound once, when the binding
// is created, by ClassBinder: every schema field gets the property that holds it, a compiled
// getter and what turns its value into what a record holds, and the classes of the owned
// values it holds are bound with it. Reads and writes afterwards use only those delegates.
internal sealed class EntityBinding<TEntity>
    where TEntity : class
{
    // One binding per schema and class, shared by every database that uses the schema.
    private static readonly ConditionalWeakTable<LatticeSchema, EntityBinding<TEntity>> Cache = [];

    private readonly Func<TEntity> _create;
    private readonly BoundProperty[] _properties;

    // For an entity type with a version: sets the property of the version to the version of a state
    // (VersionSetter).
    private readonly Action<TEntity, RevisionParts>? _setVersion;

    private EntityBinding(LatticeEntityType entityType, Func<TEntity> create, BoundProperty[] properties, Action<TEntity, RevisionParts>? setVersion)
    {
        EntityType = entityType;
        _create = create;
        _properties = properties;
        _setVersion = setVersion;
    }

    public LatticeEntityType EntityType { get; }

    // The property of every field, by LatticeField.Ordinal, for a reader that sets the stored values
    // without boxing them: the engine, which compiles its own setters from their accessors.
    public IReadOnlyList<BoundProperty> Properties => _properties;

    // A new object of the class, made by its public parameterless constructor.
    public TEntity CreateObject() => _create();

    public static EntityBinding<TEntity> For(LatticeSchema schema) => Cache.GetValue(schema, Create);

    // The values of the key fields of the entity by ordinal, the rest null, as the class holds them: what a
    // delete given the entity takes of it (FieldValues.KeyOfEntity).
    public object?[] KeyValues(TEntity entity)
    {
        var values = new object?[_properties.Length];
        foreach (var field in EntityType.PrimaryKey)
        {
            values[field.Ordinal] = _properties[field.Ordinal].Get(entity);
        }

        return values;
    }

    private static EntityBinding<TEntity> Create(LatticeSchema schema)
    {
        var type = typeof(TEntity);
        if (!schema.TryGetEntityType(type, out var entityType))
        {
            throw new LatticeException(
                LatticeErrorEnum.BindingFailed,
                $"The schema declares no entity type for the .NET class {type.FullName}. Declare it with \"ClrType\": \"{type.FullName}\", or access the entity type by name.");
        }

        var constructor = ClassBinder.Constructor(type, $"the class of entity type '{entityType.Name}'");
        var binder = new ClassBinder(entityType);

        // The fields are in the order of their ordinals.
        var properties = entityType.Fields.Select(field => binder.Bind(type, field, entityType.Name)).ToArray();
        ClassBinder.CheckUnstored(type, entityType.Fields, entityType.Name);

        var create = Expression.Lambda<Func<TEntity>>(Expression.New(constructor)).Compile();
        var setVersion = entityType.Version is { } version ? VersionSetter(properties[version.Ordinal]) : null;
        return new EntityBinding<TEntity>(entityType, create, properties, setVersion);
    }

    // For an entity type with a version: what a replace or a delete given the entity expects of the state it
    // finds, from the version the entity holds.
    public ExpectedState ExpectedVersion(TEntity entity)
    {
        var version = EntityType.Version!;
        return VersionValues.Expected(version, _properties[version.Ordinal].Get(entity));
    }

    // For an entity type with a version: sets the version of the state given into the entity, which a read
    // fills and a successful write leaves in the object it was passed. An Int64 version is not boxed.
    public void SetVersion(TEntity entity, in RevisionParts state) => _setVersion!(entity, state);

    // Calls the set accessor of the property with the version of the state, the Int64 version or the text of
    // the revision, converted to the type of the property.
    private static Action<TEntity, RevisionParts> VersionSetter(BoundProperty property)
    {
        var entity = Expression.Parameter(typeof(TEntity), "entity");
        var state = Expression.Parameter(typeof(RevisionParts), "state");
        var revisionText = typeof(LatticeRevision).GetMethod(nameof(LatticeRevision.ToString), Type.EmptyTypes)!;

        Expression version = property.Field.Declaration.Type == LatticeFieldTypeEnum.Int64
            ? Expression.Property(state, nameof(RevisionParts.Int64Version))
            : Expression.Call(Expression.Property(state, nameof(RevisionParts.Revision)), revisionText);
        var propertyType = property.Property.PropertyType;
        Expression converted = propertyType == version.Type ? version : Expression.Convert(version, propertyType);
        var setter = Expression.Call(entity, property.SetAccessor, converted);

        return Expression.Lambda<Action<TEntity, RevisionParts>>(setter, entity, state).Compile();
    }

    // Entity -> values to store, in the form a record holds and checked against the schema at
    // every depth, property by property in the order of the fields. The value of each property is
    // checked against the bound of one value before the rest of the validation of that property, so a
    // value above it is refused before it is taken; a String or Binary value inside a collection or an
    // owned value is checked where the binding descends into it, before it is copied (ClassBinder). A
    // record is checked otherwise: every field against the bound first, then the rest
    // (RecordValues.Submit). The result shares the byte arrays of
    // the fields of the entity, checked to be byte[] as a copy is: the engine copies each once, into
    // its own memory, while the write runs, and the caller keeps the entity unchanged until the write
    // completes (BoundProperty.Take; RecordValues.Submit says the same of a record).
    public object?[] ValuesForWrite(TEntity entity)
    {
        var values = new object?[_properties.Length];
        foreach (var property in _properties)
        {
            // The version of the entity is not taken: the root stores the unset value whatever the object holds.
            if (ReferenceEquals(property.Field, EntityType.Version))
            {
                values[property.Field.Ordinal] = VersionValues.Unset(property.Field);
                continue;
            }

            var value = property.Get(entity);
            if (value is not null)
            {
                if (!ValueBound.Holds(property.Field.Declaration, value, EntityType.StringEncoding))
                {
                    throw new LatticeException(LatticeErrorEnum.ValidationFailed, $"{EntityType.Name}.{property.Field.Name} {ValueBound.Problem}");
                }

                values[property.Field.Ordinal] = property.Take(value);
            }
            else if (!property.Field.Declaration.IsNullable)
            {
                throw new LatticeException(LatticeErrorEnum.ValidationFailed, $"{EntityType.Name}.{property.Field.Name} is required and has no value.");
            }
        }

        return values;
    }
}
