using Moltaro.Lattice.Engine.Tests.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Silence.ChildSilence;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Silence.Breaker;

// Signs of life at the shortest interval, on the clock of the machine, between the frames of many requests. The master
// ends a connection whose heartbeat lies inside a request; its own wait stands still, so that nothing else ends it.
public sealed class HeartbeatsBesideWritesProbes(ITestOutputHelper output)
{
    [Fact]
    public async Task Requests_of_every_size_and_heartbeats_of_the_shortest_interval_never_meet_and_every_write_runs_once()
    {
        const int Writers = 4;
        const int Writes = 60;
        await using var master = await ReplicationNodes.OpenMasterAsync(MasterOptions(PieceSchema.Schema, TimeSpan.FromMilliseconds(3)),
            new EngineTestInputs { Time = new StillTime() });
        await using var relay = FrameRelay.Start(master.ListenUri!);
        await using var child = await ReplicationNodes.OpenChildAsync(ChildOptions(relay.Address), new EngineTestInputs { ChildSilenceTime = TimeProvider.System });
        var before = master.Position.Sequence;

        await Task.WhenAll(Enumerable.Range(0, Writers).Select(writer => Task.Run(async () =>
        {
            var random = new Random(writer);
            for (var write = 0; write < Writes; write++)
            {
                var data = random.Next(3) switch { 0 => 8, 1 => random.Next(20_000), _ => random.Next(400_000) };
                await child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Patterned((writer * 1000) + write, data)).AsTask().WaitAsync(Bound);
                if (random.Next(2) == 0)
                {
                    await Task.Delay(random.Next(20));
                }
            }
        }))).WaitAsync(Bound);

        Assert.Equal(before + (Writers * Writes), master.Position.Sequence);
        Assert.Equal(LatticeConnectionStateEnum.Connected, child.GetLocalStatus().Connection);
        Assert.True(Heartbeats(relay) > 0, "The child sent no heartbeat.");
        output.WriteLine($"{Heartbeats(relay)} heartbeats beside {Writers * Writes} requests.");
    }
}
