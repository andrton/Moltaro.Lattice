using Moltaro.Lattice.PostgreSql.Tests.Failures;
using Moltaro.Lattice.PostgreSql.Tests.Failures.GivenUp;
using Moltaro.Lattice.TestNode;

namespace Moltaro.Lattice.PostgreSql.Tests.Processes;

// A process that closes its master and returns from its Main ends by itself, whatever call to the store is still out.
[Collection<EncryptedServerCollection>]
public sealed class EndOfProcessTests(EncryptedServer encrypted)
{
    [PostgreSqlTheory]
    [InlineData(HangingMaster.Open)]
    [InlineData(HangingMaster.Commit)]
    [InlineData(HangingMaster.Save)]
    [InlineData(HangingMaster.Close)]
    public async Task A_process_ends_by_itself_beside_a_call_that_holds_its_thread_for_ever(string call)
    {
        var server = await encrypted.StartedAsync();
        await using var node = new Node(HangingMaster.Command + call, server.ConnectionString, $"process_{call}");

        await node.EndsByItselfAsync($"the call of its store: {call}");
    }

    [PostgreSqlTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_process_ends_by_itself_after_its_path_to_the_store_went_silent_before_a_write(bool tls)
    {
        var server = await encrypted.StartedAsync();
        await using var proxy = new NetworkProxy(server.ConnectionString);
        await using var node = new Node(HangingMaster.Command + HangingMaster.Path, EncryptedServer.ConnectionString(proxy, tls),
            $"process_path_{tls}".ToLowerInvariant());
        Assert.Equal(nameof(LatticeDatabaseStateEnum.Ready), await node.ReadAsync<string>());
        proxy.StopReceiving();
        proxy.SilenceOpen();
        node.CloseInput();

        await node.EndsByItselfAsync("a path to its store that is silent");
    }
}
