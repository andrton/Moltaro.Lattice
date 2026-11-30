using System.Reflection;

namespace Moltaro.Lattice.TestSupport.Dependencies;

// The cycles between the folders of an assembly, a folder being a namespace (AGENTS.md, principle 11):
// folders depend on each other in one direction. A namespace depends on another when a type of the first
// names a type of the second, declared in the same assembly, in its signature: its base type, its
// interfaces, the types of its fields, properties and events, and the parameters and return types of its
// methods and constructors, with their generic arguments and element types. Method bodies are not read,
// and neither are the types the compiler generates for them. An edge between a namespace and one of its
// own descendants or ancestors is left out, since the entry point of a folder may call into its
// sub-folders. What is left must have no cycle of any length.
internal static class NamespaceCycles
{
    private const BindingFlags Declared = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static |
        BindingFlags.Instance | BindingFlags.DeclaredOnly;

    // Every group of namespaces that reach each other, each written as one cycle through them and the other
    // namespaces of the group; empty when the folders depend on each other in one direction.
    public static IReadOnlyList<string> In(Assembly assembly)
    {
        var edges = Edges(assembly);
        var cycles = new List<string>();
        foreach (var group in StronglyConnected(edges))
        {
            var cycle = CycleThrough(group, edges);
            var others = group.Except(cycle).ToArray();
            cycles.Add(string.Join(" -> ", cycle) + (others.Length == 0 ? "" : $", with {string.Join(", ", others)}"));
        }

        return cycles;
    }

    private static Dictionary<string, SortedSet<string>> Edges(Assembly assembly)
    {
        var edges = new Dictionary<string, SortedSet<string>>(StringComparer.Ordinal);
        foreach (var type in assembly.GetTypes())
        {
            if (type.Namespace is not { } from || IsGenerated(type))
            {
                continue;
            }

            if (!edges.TryGetValue(from, out var targets))
            {
                targets = new SortedSet<string>(StringComparer.Ordinal);
                edges.Add(from, targets);
            }

            foreach (var named in Signature(type))
            {
                foreach (var to in Namespaces(named, assembly))
                {
                    if (!IsAncestorOrDescendant(from, to))
                    {
                        targets.Add(to);
                    }
                }
            }
        }

        return edges;
    }

    private static IEnumerable<Type> Signature(Type type)
    {
        if (type.BaseType is { } baseType)
        {
            yield return baseType;
        }

        foreach (var implemented in type.GetInterfaces())
        {
            yield return implemented;
        }

        foreach (var field in type.GetFields(Declared))
        {
            yield return field.FieldType;
        }

        foreach (var property in type.GetProperties(Declared))
        {
            yield return property.PropertyType;
        }

        foreach (var declaredEvent in type.GetEvents(Declared))
        {
            if (declaredEvent.EventHandlerType is { } handler)
            {
                yield return handler;
            }
        }

        foreach (var method in type.GetMethods(Declared))
        {
            yield return method.ReturnType;
            foreach (var parameter in method.GetParameters())
            {
                yield return parameter.ParameterType;
            }
        }

        foreach (var constructor in type.GetConstructors(Declared))
        {
            foreach (var parameter in constructor.GetParameters())
            {
                yield return parameter.ParameterType;
            }
        }
    }

    // The namespaces of the assembly that a type of a signature names: its own, and those of its element
    // type and of its generic arguments.
    private static IEnumerable<string> Namespaces(Type named, Assembly assembly)
    {
        if (named.HasElementType)
        {
            foreach (var inner in Namespaces(named.GetElementType()!, assembly))
            {
                yield return inner;
            }

            yield break;
        }

        if (named.IsGenericType && !named.IsGenericTypeDefinition)
        {
            foreach (var argument in named.GetGenericArguments())
            {
                foreach (var inner in Namespaces(argument, assembly))
                {
                    yield return inner;
                }
            }
        }

        if (!named.IsGenericParameter && named.Assembly == assembly && named.Namespace is { } found)
        {
            yield return found;
        }
    }

    // A type the compiler made for a method body (a closure, a state machine) or nested in one.
    private static bool IsGenerated(Type type) =>
        type.Name.StartsWith('<') || (type.DeclaringType is { } declaring && IsGenerated(declaring));

    private static bool IsAncestorOrDescendant(string from, string to) =>
        from == to || from.StartsWith(to + ".", StringComparison.Ordinal) || to.StartsWith(from + ".", StringComparison.Ordinal);

    // The groups of more than one namespace in which each reaches every other (Tarjan's algorithm).
    private static List<SortedSet<string>> StronglyConnected(Dictionary<string, SortedSet<string>> edges)
    {
        var index = new Dictionary<string, int>(StringComparer.Ordinal);
        var lowest = new Dictionary<string, int>(StringComparer.Ordinal);
        var stack = new Stack<string>();
        var onStack = new HashSet<string>(StringComparer.Ordinal);
        var groups = new List<SortedSet<string>>();

        void Visit(string node)
        {
            index[node] = index.Count;
            lowest[node] = index[node];
            stack.Push(node);
            onStack.Add(node);
            foreach (var next in edges.GetValueOrDefault(node) ?? [])
            {
                if (!index.ContainsKey(next))
                {
                    Visit(next);
                    lowest[node] = Math.Min(lowest[node], lowest[next]);
                }
                else if (onStack.Contains(next))
                {
                    lowest[node] = Math.Min(lowest[node], index[next]);
                }
            }

            if (lowest[node] != index[node])
            {
                return;
            }

            var group = new SortedSet<string>(StringComparer.Ordinal);
            string member;
            do
            {
                member = stack.Pop();
                onStack.Remove(member);
                group.Add(member);
            }
            while (member != node);

            if (group.Count > 1)
            {
                groups.Add(group);
            }
        }

        foreach (var node in edges.Keys.Order(StringComparer.Ordinal))
        {
            if (!index.ContainsKey(node))
            {
                Visit(node);
            }
        }

        return groups;
    }

    // One cycle that starts and ends at the first namespace of the group: the shortest way back to it
    // inside the group.
    private static List<string> CycleThrough(SortedSet<string> group, Dictionary<string, SortedSet<string>> edges)
    {
        var start = group.Min!;
        var previous = new Dictionary<string, string>(StringComparer.Ordinal);
        var waiting = new Queue<string>([start]);
        while (waiting.Count > 0)
        {
            var node = waiting.Dequeue();
            foreach (var next in edges.GetValueOrDefault(node) ?? [])
            {
                if (next == start)
                {
                    var cycle = new List<string> { start };
                    for (var back = node; back != start; back = previous[back])
                    {
                        cycle.Insert(1, back);
                    }

                    cycle.Add(start);
                    return cycle;
                }

                if (group.Contains(next) && !previous.ContainsKey(next))
                {
                    previous.Add(next, node);
                    waiting.Enqueue(next);
                }
            }
        }

        return [.. group];
    }
}
