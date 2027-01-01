namespace Moltaro.Lattice.Schema.Compilation;

// Builds the secondary indexes of an entity type from their drafts, for SchemaBuilder.
//
// A part of an index is a path of steps: a field of the entity type, and from there through owned
// values to the indexed value, which has an equality of its own, see FieldTypes.HasEquality. A word
// after the field of a collection names its members; a path goes through one collection at most, and
// every part of the index that goes through one goes through the same. An index names a part once: two
// parts are the same when they have the same fields and the same word in the same order, whether a path
// of one field was written as its identity or as a list of it.
internal static class IndexBuilder
{
    public static LatticeIndex[] Build(string entityName, IReadOnlyList<LatticeField> fields, IReadOnlyList<IndexDraft> drafts)
    {
        var indexes = new LatticeIndex[drafts.Count];
        var ids = new Dictionary<int, string>();
        var names = new HashSet<string>(StringComparer.Ordinal);

        for (var position = 0; position < drafts.Count; position++)
        {
            var draft = drafts[position];
            if (string.IsNullOrWhiteSpace(draft.Name))
            {
                throw SchemaBuilder.Invalid($"an index of entity type '{SchemaBuilder.Shown(entityName)}' has no name.");
            }

            var place = $"index '{SchemaBuilder.Shown(entityName)}.{SchemaBuilder.Shown(draft.Name)}'";
            SchemaBuilder.CheckIdentity(draft.Id, place, ids);
            if (!names.Add(draft.Name))
            {
                throw SchemaBuilder.Invalid($"{place} is declared twice.");
            }

            if (draft.Parts.Count == 0)
            {
                throw SchemaBuilder.Invalid($"{place} has no fields.");
            }

            indexes[position] = new LatticeIndex(draft.Id, draft.Name, BuildParts(entityName, fields, draft, place), draft.IsUnique);
        }

        return indexes;
    }

    private static LatticeIndexPart[] BuildParts(string entityName, IReadOnlyList<LatticeField> fields, in IndexDraft draft, string place)
    {
        var parts = new LatticeIndexPart[draft.Parts.Count];
        LatticeIndexPart? overMembers = null;

        for (var position = 0; position < parts.Length; position++)
        {
            var part = BuildPart(entityName, fields, draft.Parts[position], place);
            if (Array.FindIndex(parts, 0, position, other => other.Member == part.Member && other.Path.SequenceEqual(part.Path)) >= 0)
            {
                throw SchemaBuilder.Invalid($"{place} covers the field '{Spelled(part.Path, part.CollectionStep, part.Member)}' twice.");
            }

            parts[position] = part;
            if (part.CollectionStep < 0)
            {
                continue;
            }

            if (draft.IsUnique)
            {
                throw SchemaBuilder.Invalid($"{place} is unique and covers the members of '{Spelled(CollectionOf(part))}'; an index over the members of a collection cannot be unique.");
            }

            overMembers ??= part;
            if (!CollectionOf(overMembers).SequenceEqual(CollectionOf(part)))
            {
                throw SchemaBuilder.Invalid($"{place} covers the members of '{Spelled(CollectionOf(overMembers))}' and of '{Spelled(CollectionOf(part))}'; the parts of an index go through one collection, by one path.");
            }
        }

        return parts;
    }

    private static LatticeIndexPart BuildPart(string entityName, IReadOnlyList<LatticeField> fields, IReadOnlyList<IndexStep> steps, string place)
    {
        if (steps.Count == 0)
        {
            throw SchemaBuilder.Invalid($"{place} has a part with an empty path; a part names at least one field.");
        }

        var path = new List<LatticeField>(steps.Count);
        var collectionStep = -1;
        var member = CollectionMemberEnum.None;
        var candidates = fields;
        var owner = $"entity type '{SchemaBuilder.Shown(entityName)}'";

        // What the steps so far lead to; null before the first.
        LatticeValueDeclaration? reached = null;

        foreach (var step in steps)
        {
            if (!step.IsField)
            {
                // The field before the word, which a word at the start of a path and one after another word do not have.
                var collection = collectionStep == path.Count - 1 ? null : reached;
                reached = LatticeIndexPart.MemberOf(collection, step.Member)
                    ?? throw SchemaBuilder.Invalid($"{place} has the word \"{step.Member}\" in a path after '{Spelled(path, collectionStep, member)}'; \"Element\" follows the field of a List or a Set, \"Key\" and \"Value\" that of a Map.");

                if (collectionStep >= 0)
                {
                    throw SchemaBuilder.Invalid($"{place} has a path through two collections, '{Spelled(path.Take(collectionStep + 1))}' and '{Spelled(path, collectionStep, member)}'; a path goes through one at most.");
                }

                collectionStep = path.Count - 1;
                member = step.Member;
                continue;
            }

            if (reached is not null)
            {
                var ownedType = reached.OwnedType
                    ?? throw SchemaBuilder.Invalid($"{place} has a path through the {reached.Type} field '{Spelled(path, collectionStep, member)}'; a path goes on through an Owned value, and through a collection by the word \"Element\", \"Key\" or \"Value\" after its field.");

                candidates = ownedType.Fields;
                owner = $"owned type '{SchemaBuilder.Shown(ownedType.Name)}'";
            }

            var field = candidates.FirstOrDefault(candidate => candidate.Id == step.FieldId)
                ?? throw SchemaBuilder.Invalid($"{place} refers to the field id {step.FieldId}, which {owner} does not have.");

            path.Add(field);
            reached = field.Declaration;
        }

        if (!FieldTypes.HasEquality(reached!.Type))
        {
            throw SchemaBuilder.Invalid($"{place} covers the {reached.Type} field '{Spelled(path, collectionStep, member)}'; a part of an index ends at a scalar that is not Binary, an Enum or a Reference.");
        }

        return new LatticeIndexPart([.. path], collectionStep, member);
    }

    // The path of the collection a part goes through, its field included.
    private static IEnumerable<LatticeField> CollectionOf(LatticeIndexPart part) => part.Path.Take(part.CollectionStep + 1);

    // A path by name, from the entity type down, with the word after the field of a collection: Home.City, Lines.Element.Price.
    private static string Spelled(IEnumerable<LatticeField> path, int collectionStep = -1, CollectionMemberEnum member = CollectionMemberEnum.None) =>
        SchemaBuilder.Shown(string.Join(".", path.Select((step, position) => position == collectionStep ? $"{step.Name}.{member}" : step.Name)));
}
