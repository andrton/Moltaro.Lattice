using Moltaro.Lattice.Engine.Tests.Fixture;
using Moltaro.Lattice.Measurements;
using Moltaro.Lattice.Measurements.Reference;
using Moltaro.Lattice.Measurements.Sides;
using Moltaro.Lattice.Measurements.Workload;

namespace Moltaro.Lattice.Engine.Tests.Gate;

// The three sides of the memory comparison loaded with the full form of the fixture once for the tests of
// SideAgreementTests, and taken through the order of the gate: after load, after the churn trace, and
// after a few cycles of the write trace. Loading 121,000 roots and churning them takes seconds, so it is
// done once, and in a fixed order, whatever order the tests run in: the first test that asks for the
// states starts the work, and every test reads what was recorded at each point. Nothing is done before a
// test asks, so a class whose tests are all skipped costs nothing.
public sealed class LoadedSides : IAsyncDisposable
{
    // How many cycles of the write trace every side makes after the churn trace.
    public const int WriteCycles = 3;

    private readonly Lazy<Task<SideStates>> _states;

    private readonly List<IFixtureSide> _sides = [];

    public LoadedSides() => _states = new(RunAsync);

    internal Task<SideStates> States => _states.Value;

    public async ValueTask DisposeAsync()
    {
        foreach (var side in _sides)
        {
            if (side is IAsyncDisposable disposable)
            {
                await disposable.DisposeAsync();
            }
        }
    }

    private async Task<SideStates> RunAsync()
    {
        using var bound = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var cancellationToken = bound.Token;
        var (schema, records) = GeneratedRecords.Of(FixtureForms.Full);

        _sides.Add(await EngineSide.LoadAsync(schema, records, new EngineTestInputs(), cancellationToken));
        _sides.Add(ManagedReference.Load(TextVariantEnum.String, schema, records));
        _sides.Add(ManagedReference.Load(TextVariantEnum.Utf8, schema, records));

        // The reads every side answers at each point: four blocks of the read mix, the first views of the
        // stream, and range reads near the end of an index, where fewer than 20 entities match.
        List<ReadRequest> requests =
        [
            .. ReadMix.Generate(GateHarness.Seed).Take(4 * ReadMix.BlockLength),
            .. ReadMix.Views(GateHarness.Seed).Take(500),
            new ReadRequest(ReadClassEnum.Range, "Role", null, "ByName", null, null, "role-0995", false),
            new ReadRequest(ReadClassEnum.Range, "Group", null, "ByName", null, null, "group-09990", false),
            new ReadRequest(ReadClassEnum.Range, "Group", null, "ByName", null, null, "group-10000", false),
        ];

        var afterLoad = Observe(requests);

        foreach (var step in RoundTripChurn.Steps(schema, records))
        {
            foreach (var side in _sides)
            {
                await side.ApplyAsync(step, cancellationToken);
            }
        }

        var afterChurn = Observe(requests);
        var trace = new WriteTrace(schema, records);

        for (var cycle = 0L; cycle < WriteCycles; cycle++)
        {
            foreach (var call in trace.Cycle(cycle))
            {
                foreach (var side in _sides)
                {
                    await side.WriteAsync(call, cancellationToken);
                }
            }
        }

        var afterWrites = Observe([]);

        return new SideStates([.. _sides.Select(side => side.Name)], requests, afterLoad, afterChurn, afterWrites);
    }

    // The digest of every side, and its answers to the requests given.
    private SidePoint Observe(List<ReadRequest> requests) => new(
        [.. _sides.Select(side => ReferenceFixture.Digest(side.Records()))],
        [.. _sides.Select(side => (IReadOnlyList<ReadAnswer>)[.. requests.Select(side.Read)])]);
}
