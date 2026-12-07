using System.Text;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Fixture;
using Moltaro.Lattice.Measurements;
using Moltaro.Lattice.Measurements.Allocation;
using Moltaro.Lattice.Measurements.Footprint;
using Moltaro.Lattice.Measurements.Reference;
using Moltaro.Lattice.Measurements.Sides;
using Moltaro.Lattice.Measurements.Workload;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Gate.Sides;

// The three sides of the memory comparison loaded with the full form of the fixture once for the tests of
// this folder, and taken through the order of the gate, with a plain model of the fixture (RecordModel)
// beside them that takes the same changes: after load, at the moved state of the first pass of the churn
// trace, after the whole churn trace, and after a few cycles of the write trace. At every point every side
// answers the same reads, and the model says how many entities each finds. The engine is opened with an
// independent counting allocator, and at the two points the gate compares it is settled and its footprint
// read, and each variant of the reference is asked for the instances of its shared text. Loading 121,000
// roots and churning them takes seconds, so it is done once, and in a fixed order, whatever order the tests
// run in: the first test that asks for the states starts the work, and every test reads what was recorded.
// Nothing is done before a test asks, so a class whose tests are all skipped costs nothing. Each wait on
// the engine has TestWait.Bound of its own: each write of a side and each settle from its start to its end
// (StepAsync), and in the load the open and each insert, the bound armed again as the load takes each
// record, until it takes the next (BoundEach). One that hangs fails the tests; the work between the steps,
// and the whole work, have no bound, since a loaded machine only makes them slower.
public sealed class LoadedSides : IAsyncDisposable
{
    // How many cycles of the write trace every side makes after the churn trace.
    public const int WriteCycles = 3;

    private readonly Lazy<Task<SideStates>> _states;

    private readonly List<IFixtureSide> _sides = [];

    private readonly List<ManagedReference> _references = [];

    private readonly CountingAllocator _allocator = new();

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
        var (schema, records) = GeneratedRecords.Of(FixtureForms.Full);
        var model = new RecordModel();

        EngineSide engine;

        using (var load = new CancellationTokenSource(Bound))
        {
            engine = await EngineSide.LoadAsync(schema, BoundEach(records, load), new EngineTestInputs { Allocator = _allocator }, load.Token);
        }

        _sides.Add(engine);
        _references.Add(ManagedReference.Load(TextVariantEnum.String, schema, records));
        _references.Add(ManagedReference.Load(TextVariantEnum.Utf8, schema, records));
        _sides.AddRange(_references);

        // The reads every side answers at every point: four blocks of the read mix, the first views of the
        // stream, range reads near the end of an index, where fewer than 20 entities match, and the probes
        // of the comparers.
        List<ReadRequest> reads =
        [
            .. ReadMix.Generate(GateHarness.Seed).Take(4 * ReadMix.BlockLength),
            .. ReadMix.Views(GateHarness.Seed).Take(500),
            new ReadRequest(ReadClassEnum.Range, "Role", null, "ByName", null, null, "role-0995", false),
            new ReadRequest(ReadClassEnum.Range, "Group", null, "ByName", null, null, "group-09990", false),
            new ReadRequest(ReadClassEnum.Range, "Group", null, "ByName", null, null, "group-10000", false),
            .. ComparerProbes.All(),
        ];

        var afterLoad = await ObserveAsync("after load", engine, model, reads, [], FootprintPhaseEnum.AfterLoad);

        await ApplyAsync(RoundTripChurn.Away(schema, records), model);
        var moved = await ObserveAsync("moved", engine, model, reads, MovedReads(reads), null);

        await ApplyAsync(RoundTripChurn.Return(schema, records), model);
        var afterChurn = await ObserveAsync("after churn", engine, model, reads, [], FootprintPhaseEnum.AfterChurn);

        var trace = new WriteTrace(schema, records);
        var written = new List<ReadRequest>();

        for (var cycle = 0L; cycle < WriteCycles; cycle++)
        {
            foreach (var call in trace.Cycle(cycle))
            {
                foreach (var side in _sides)
                {
                    await StepAsync(bound => side.WriteAsync(call.Changes, bound).AsTask());
                }

                foreach (var change in call.Changes)
                {
                    model.Apply(change);
                    written.AddRange(WrittenReads(change));
                }
            }
        }

        var afterWrites = await ObserveAsync("after writes", engine, model, reads, written, null);

        return new SideStates([.. _sides.Select(side => side.Name)], afterLoad, moved, afterChurn, afterWrites);
    }

    // Applies each change to every side, as one single-root write, and to the model.
    private async Task ApplyAsync(IEnumerable<RootChange> changes, RecordModel model)
    {
        foreach (var change in changes)
        {
            foreach (var side in _sides)
            {
                await StepAsync(bound => side.WriteAsync([change], bound).AsTask());
            }

            model.Apply(change);
        }
    }

    // The records of the load, the bound of the load armed again for TestWait.Bound as the load takes each,
    // until it takes the next. That bounds each insert on its own only because EngineSide.LoadAsync takes one
    // record, awaits its insert and only then takes the next; if it took every record first, the whole load
    // would fall back under one bound.
    private static IEnumerable<LatticeRecord> BoundEach(IEnumerable<LatticeRecord> records, CancellationTokenSource bound)
    {
        foreach (var record in records)
        {
            bound.CancelAfter(Bound);

            yield return record;
        }
    }

    // One wait on the engine, with TestWait.Bound of its own from its start to its end.
    private static async Task StepAsync(Func<CancellationToken, Task> step)
    {
        using var bound = new CancellationTokenSource(Bound);

        await step(bound.Token);
    }

    // Every side's digest and answers at one point, and what the model finds for each read; at a point the
    // gate compares, given by its phase, the engine is settled and its footprint read first.
    private async Task<SidePoint> ObserveAsync(string name, EngineSide engine, RecordModel model, List<ReadRequest> reads,
        List<ReadRequest> pointReads, FootprintPhaseEnum? phase)
    {
        EngineRest? rest = null;
        List<TextSharing> sharing = [];

        if (phase is { } footprintPhase)
        {
            await StepAsync(engine.SettleAsync);
            rest = Rest(engine, footprintPhase);
            sharing.AddRange(Sharing());
        }

        List<ReadRequest> requests = [.. reads, .. pointReads];
        var expected = new ModelAnswers(model);

        return new SidePoint(
            name,
            requests,
            reads.Count,
            [.. _sides.Select(side => ReferenceFixture.Digest(side.Records()))],
            [.. _sides.Select(side => (IReadOnlyList<ReadAnswer>)[.. requests.Select(side.Read)])],
            [.. requests.Select(expected.Count)],
            rest,
            sharing);
    }

    // For every variant of the reference and every sharing probe, whether its two roots hold the text as
    // one instance, and what that instance is.
    private IEnumerable<TextSharing> Sharing()
    {
        foreach (var reference in _references)
        {
            foreach (var probe in SharingProbes.All())
            {
                var first = reference.StoredText(probe.EntityType, probe.FirstKey, probe.Field, probe.Text);
                var second = reference.StoredText(probe.EntityType, probe.SecondKey, probe.Field, probe.Text);
                var text = first is byte[] bytes ? Encoding.UTF8.GetString(bytes) : (string)first;

                yield return new TextSharing(reference.Name, probe, ReferenceEquals(first, second), text, first is byte[]);
            }
        }
    }

    // The engine at rest: the native component of its footprint beside the independent allocator, the
    // arena and the budget, and what is retired, prepared, queued or pending. The managed component is
    // measured only in a process of its own, so none is given here.
    private EngineRest Rest(EngineSide engine, FootprintPhaseEnum phase)
    {
        var footprint = EngineFootprint.Read(engine, _allocator, phase, managedRetainedBytes: 0);
        var held = engine.Database.InspectHeld();
        var counters = engine.Database.Counters;

        return new EngineRest(
            footprint.NativeGrantedBytes,
            _allocator.Snapshot().Held,
            (long)counters.Arena.Segments * held.SegmentBytes,
            (long)held.GrantedSegments * held.SegmentBytes,
            counters.Arena.RetiredBytes,
            counters.Arena.PreparedBytes,
            engine.Database.ReservedNodeBytes(),
            counters.RetiredIndexBytes,
            counters.QueuedWrites,
            counters.PendingDeliveryBytes);
    }

    // At the moved state: each exact lookup and range read of the mix again with the values that the root
    // that held its values has in its moved form, which have to be found as the original values were.
    private static List<ReadRequest> MovedReads(List<ReadRequest> reads)
    {
        var holders = Holders();
        var result = new List<ReadRequest>();

        foreach (var read in reads.Where(read => read.Class is ReadClassEnum.ExactIndex or ReadClassEnum.Range))
        {
            var value = read.From ?? read.Second ?? read.First;

            if (value is null || !holders.TryGetValue((read.EntityType, read.Index!, value), out var holder))
            {
                continue;
            }

            var moved = RoundTripChurn.Moved(holder);

            // Every read of the mix has an arm of its own: an exact read carries its values in First and
            // Second, a range read its leading value in First and its bound in From. A read of no arm is
            // refused, so that no read is left unmoved.
            result.Add((read.Class, read.EntityType, read.Index) switch
            {
                (ReadClassEnum.ExactIndex, "User", "ByLogin") => read with { First = (string)moved["Login"]! },
                (ReadClassEnum.ExactIndex, "User", "ByEmail") => read with { First = (string)moved["Email"]! },
                (ReadClassEnum.ExactIndex, "Setting", "BySectionAndName") => read with { First = (string)moved["Section"]!, Second = (string)moved["Name"]! },
                (ReadClassEnum.ExactIndex, "Group" or "Role", "ByName") => read with { First = (string)moved["Name"]! },
                (ReadClassEnum.Range, "User", "ByRegionAndLogin") => read with { First = (string)moved["Region"]!, From = (string)moved["Login"]! },
                (ReadClassEnum.Range, "Setting", "BySectionAndName") => read with { First = (string)moved["Section"]! },
                (ReadClassEnum.Range, "Group" or "Role", "ByName") => read with { From = (string)moved["Name"]! },
                _ => throw new InvalidOperationException($"No moved form is known for the read {read}."),
            });
        }

        return result;
    }

    // The root of the fixture that holds the value a read of the mix names last, by type and index: the
    // Login, the Email or the Name it looks up or starts from, or for a range of settings its Section.
    private static Dictionary<(string EntityType, string Index, string Value), LatticeRecord> Holders()
    {
        var holders = new Dictionary<(string, string, string), LatticeRecord>();

        foreach (var user in GeneratedRecords.Of(FixtureForms.Full, "User"))
        {
            holders[("User", "ByLogin", (string)user["Login"]!)] = user;
            holders[("User", "ByEmail", (string)user["Email"]!)] = user;
            holders[("User", "ByRegionAndLogin", (string)user["Login"]!)] = user;
        }

        foreach (var group in GeneratedRecords.Of(FixtureForms.Full, "Group"))
        {
            holders[("Group", "ByName", (string)group["Name"]!)] = group;
        }

        foreach (var role in GeneratedRecords.Of(FixtureForms.Full, "Role"))
        {
            holders[("Role", "ByName", (string)role["Name"]!)] = role;
        }

        foreach (var setting in GeneratedRecords.Of(FixtureForms.Full, "Setting"))
        {
            holders[("Setting", "BySectionAndName", (string)setting["Name"]!)] = setting;
            holders.TryAdd(("Setting", "BySectionAndName", (string)setting["Section"]!), setting);
        }

        return holders;
    }

    // After a change of the write trace: a read of the root by its key, and for an assigned name of a
    // group an exact lookup of the new name.
    private static IEnumerable<ReadRequest> WrittenReads(RootChange change)
    {
        yield return new ReadRequest(ReadClassEnum.Identifier, change.EntityType, change.Key, null, null, null, null, false);

        if (change is { EntityType: "Group", Kind: RootChangeKindEnum.Assign, Field: "Name" })
        {
            yield return new ReadRequest(ReadClassEnum.ExactIndex, "Group", null, "ByName", (string)change.Value!, null, null, false);
        }
    }
}
