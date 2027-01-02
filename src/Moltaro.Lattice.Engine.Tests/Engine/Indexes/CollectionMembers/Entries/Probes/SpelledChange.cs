using Moltaro.Lattice.Access;
using Moltaro.Lattice.TestSupport.Indexes.CollectionMembers;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.CollectionMembers.Entries.Probes;

// Draws the next state of a shelf whose members are the few values of Spellings: one of two equal members goes, or both, one
// comes back or changes its spelling or its place. With an update it gives that the same change as commands.
internal sealed class SpelledChange(Random random, ShelfAccess access, object[][] groups)
{
    private const int Most = 12;

    public ShelfRow Next(ILatticeDatabase database, ShelfRow shelf, LatticeUpdate? update)
    {
        var next = shelf with { Row = random.Next(3) == 0 ? random.Next(3) : shelf.Row };
        update?.Assign("Row", next.Row);

        if (random.Next(4) != 0)
        {
            next = next with { Elements = Elements(shelf.Elements!, update) };
        }

        if (random.Next(2) == 0)
        {
            next = next with { Members = Members(shelf.Members, update) };
        }

        if (random.Next(2) == 0)
        {
            next = next with { Keyed = Keyed(shelf.Keyed, update) };
        }

        if (random.Next(2) == 0)
        {
            next = next with { Values = Values(shelf.Values, update) };
        }

        if (random.Next(2) == 0)
        {
            next = next with { Lines = [.. Elements(shelf.Lines.Select(line => line!.Value).ToArray(), null).Select(value => LineOf(value))] };
            update?.Assign("Lines", access.ToRecord(database.Schema, next)["Lines"]);
        }

        if (random.Next(2) == 0)
        {
            next = next with { Box = Box(database, shelf, update) };
        }

        return next;
    }

    public bool Same(object? left, object? right) => access.Member.Compare(left, right) == 0;

    private object?[] Elements(object?[] before, LatticeUpdate? update)
    {
        var elements = before.ToList();
        var place = random.Next(elements.Count + 1);

        switch (elements.Count > Most ? 1 : random.Next(9))
        {
            case 0 when elements.Count > 0:
                RemoveAt(random.Next(elements.Count));
                break;

            case 1 when elements.Count > 0:
                RemoveAll(elements[random.Next(elements.Count)]);
                break;

            case 2 or 3 when elements.Count > 0:
                place = random.Next(elements.Count);
                elements[place] = random.Next(4) == 0 ? Any() : Respelled(elements[place]);
                update?.ListReplace("Elements", place, elements[place]);
                break;

            case 4:
                // The other way round.
                for (var at = 0; at < elements.Count - 1; at++)
                {
                    var last = elements[^1];
                    RemoveAt(elements.Count - 1);
                    Insert(at, last);
                }

                break;

            case 5 when elements.Count > 0:
                // All of one value go, and one comes back in the same write, spelled in another way.
                var gone = elements[random.Next(elements.Count)];
                RemoveAll(gone);
                Insert(random.Next(elements.Count + 1), Respelled(gone));
                break;

            default:
                var value = Any();
                Insert(place, value);

                if (random.Next(2) == 0)
                {
                    Insert(random.Next(elements.Count + 1), Respelled(value));
                }

                break;
        }

        return [.. elements];

        void RemoveAt(int at)
        {
            elements.RemoveAt(at);
            update?.ListRemove("Elements", at);
        }

        void Insert(int at, object? value)
        {
            elements.Insert(at, value);
            update?.ListInsert("Elements", at, value);
        }

        void RemoveAll(object? value)
        {
            for (var at = elements.Count - 1; at >= 0; at--)
            {
                if (Same(elements[at], value))
                {
                    RemoveAt(at);
                }
            }
        }
    }

    // A Set has one spelling of a value, and is asked to remove it by another.
    private object?[] Members(object?[] before, LatticeUpdate? update)
    {
        var members = before.ToList();
        var value = Any();
        var place = members.FindIndex(member => Same(member, value));

        if (place >= 0)
        {
            members.RemoveAt(place);
            update?.SetRemove("Members", value);
        }

        if (place < 0 || random.Next(2) == 0)
        {
            members.Add(Respelled(value));
            update?.SetAdd("Members", members[^1]);
        }

        return [.. members];
    }

    private (object Key, int Number)[] Keyed((object Key, int Number)[] before, LatticeUpdate? update)
    {
        var entries = before.ToList();
        var key = AnyOf(groups[random.Next(groups.Length)]);
        var place = entries.FindIndex(entry => Same(entry.Key, key));

        if (place >= 0 && random.Next(3) != 0)
        {
            entries.RemoveAt(place);
            update?.MapRemove("Keyed", key);
            place = -1;

            if (random.Next(2) == 0)
            {
                return [.. entries];
            }
        }

        var entry = (Key: Respelled(key)!, Number: random.Next(3));
        update?.MapSet("Keyed", entry.Key, entry.Number);

        if (place >= 0)
        {
            entries[place] = entry;
        }
        else
        {
            entries.Add(entry);
        }

        return [.. entries];
    }

    private (int Key, object? Value)[] Values((int Key, object? Value)[] before, LatticeUpdate? update)
    {
        var entries = before.ToDictionary(entry => entry.Key, entry => entry.Value);

        for (var change = random.Next(1, 4); change > 0; change--)
        {
            var key = random.Next(6);

            if (entries.Remove(key) && random.Next(2) == 0)
            {
                update?.MapRemove("Values", key);
                continue;
            }

            entries[key] = Any();
            update?.MapSet("Values", key, entries[key]);
        }

        return [.. entries.Select(entry => (entry.Key, entry.Value))];
    }

    // No command gives an absent owned value a member or takes the whole of it away.
    private (int Key, ShelfRowLine Line)[]? Box(ILatticeDatabase database, ShelfRow shelf, LatticeUpdate? update)
    {
        if (update is null)
        {
            return random.Next(4) == 0 ? null : [.. Enumerable.Range(0, random.Next(5)).Select(key => (key, LineOf(Any())))];
        }

        if (shelf.Box is null)
        {
            return null;
        }

        var entry = (Key: random.Next(5), Line: LineOf(Any()));
        (int Key, ShelfRowLine Line)[] others = [.. shelf.Box.Where(other => other.Key != entry.Key)];

        if (others.Length < shelf.Box.Length && random.Next(2) == 0)
        {
            update.MapRemove("Box.Lines", entry.Key);

            return others;
        }

        update.MapSet("Box.Lines", entry.Key, access.OwnedLineOf(database.Schema, entry.Line));

        return [.. others, entry];
    }

    private ShelfRowLine LineOf(object? value)
    {
        var hasInner = random.Next(3) != 0;

        return new ShelfRowLine(value, random.Next(2), hasInner, hasInner ? Any() : null);
    }

    private object? Any() => random.Next(groups.Length + 1) is var group && group == groups.Length ? null : AnyOf(groups[group]);

    private object? Respelled(object? value) => value is null ? null : AnyOf(groups.Single(group => Same(group[0], value)));

    private object AnyOf(object[] group) => group[random.Next(group.Length)];
}
