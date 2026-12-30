namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.Search.ValueSets.Breaker;

// An entity as the model holds it: its key and the values of its fields by their names, a null for none.
internal sealed record EveryRow(object Id, IReadOnlyDictionary<string, object?> Values)
{
    public object? this[EveryField field] => Values[field.Name];

    public EveryEntity<TKey> ToEntity<TKey>()
        where TKey : notnull
    {
        var entity = new EveryEntity<TKey> { Id = (TKey)Id };

        foreach (var (name, value) in Values)
        {
            if (!name.StartsWith("Home.", StringComparison.Ordinal))
            {
                typeof(EveryEntity<TKey>).GetProperty(name)!.SetValue(entity, value);
            }
        }

        if (Values["Home.City"] is string city)
        {
            entity.Home = new EveryHome { City = city, Zip = (int?)Values["Home.Zip"] };
        }

        return entity;
    }

    // An absent home has no zip.
    public static EveryRow Of(object id, Dictionary<string, object?> values)
    {
        if (values["Home.City"] is null)
        {
            values["Home.Zip"] = null;
        }

        return new EveryRow(id, values);
    }
}
