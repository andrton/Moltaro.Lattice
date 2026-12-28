using System.Globalization;
using Moltaro.Lattice.Access;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Reloading.KeyedSchema;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reloading;

// The entities of one kind of primary key, each named by a number, and what an application does with them by class and by
// name. A key of the type without case is always given in another case than the entity has it.
internal abstract class KeyedType
{
    private static readonly Dictionary<string, KeyedType> Types = new()
    {
        [nameof(ByInteger)] = new KeyedType<ByInteger, ByIntegerView, long>(number => new ByInteger { Key = number }, number => number, view => view.Value),
        [nameof(ByGuid)] = new KeyedType<ByGuid, ByGuidView, Guid>(number => new ByGuid { Key = GuidOf(number) }, GuidOf, view => view.Value),
        [nameof(ByText)] = new KeyedType<ByText, ByTextView, string>(number => new ByText { Key = TextOf(number) }, TextOf, view => view.Value),
        [nameof(ByTextInAnyCase)] = new KeyedType<ByTextInAnyCase, ByTextInAnyCaseView, string>(
            number => new ByTextInAnyCase { Key = TextOf(number) }, number => TextOf(number).ToUpperInvariant(), view => view.Value),
        [nameof(ByTwo)] = new KeyedType<ByTwo, ByTwoView, PrimaryKey>(
            number => new ByTwo { Part = number, Key = TextOf(number) }, number => PrimaryKey.Create((long)number, TextOf(number)), view => view.Value),
    };

    public static IEnumerable<string> Names => Types.Keys;

    public static KeyedType Of(string name) => Types[name];

    // Every form of a read by the key, with what it is called. Each gives the value of the entity, or null without one.
    public abstract IEnumerable<(string Form, Func<long?> Read)> Reads(EngineDatabase node, int number);

    public abstract Task PutAsync(EngineDatabase node, int number, long value);

    public abstract Task<LatticeWriteResult> DeleteAsync(EngineDatabase node, int number, LatticeOperationId? repeatOf = null);

    // One write of each form: the first number is inserted by class, the second upserted by name and the third deleted.
    public abstract ILatticeWriteBatch Prepare(EngineDatabase node, int inserted, int upserted, int deleted, long value);

    public abstract LatticeUpdate PrepareUpdate(EngineDatabase node, int number, bool byName, long value);

    // Every read of each entity finds its value.
    public async Task ExpectAsync(EngineDatabase node, params (int Number, long? Value)[] entities)
    {
        foreach (var (number, value) in entities)
        {
            foreach (var (form, read) in Reads(node, number))
            {
                Expect(form, value, await ReadingThread.Run(read).WaitAsync(TestWait.Bound));
            }
        }
    }

    public static void Expect(string form, long? value, long? found) =>
        Assert.True(found == value, $"The read '{form}' found {found?.ToString(CultureInfo.InvariantCulture) ?? "nothing"}, not {value?.ToString(CultureInfo.InvariantCulture) ?? "nothing"}.");

    private static Guid GuidOf(int number) => new(number, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10);

    private static string TextOf(int number) => string.Create(CultureInfo.InvariantCulture, $"key {number}");
}
