using Moltaro.Lattice.TestSupport.Persistence;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence;

// The test provider keeps what the shared provider suite states of the journal, of the check of the stored catalog, of
// the lookup of receipts, of the line of leaderships and of a store that lost what a session saw confirmed, so that tests of the engine that rely on
// them rely on the same rules as a store.
public sealed class ControlledProviderTests
{
    [Fact]
    public Task A_commit_on_the_same_session_completes_while_a_journal_read_is_held_open_and_the_read_returns_its_interval_in_order_without_gaps() =>
        ProviderWrites.CommitDuringReadAsync(new ControlledProvider());

    [Fact]
    public Task The_check_of_the_stored_catalog_is_called_once_for_an_existing_store_and_its_refusal_leaves_the_store_as_it_was() =>
        ProviderConformance.CatalogCheckAsync(new ControlledProvider());

    [Fact]
    public Task One_lookup_returns_a_receipt_or_null_for_each_operation_in_the_order_asked_also_for_none_for_one_asked_twice_and_for_more_than_a_group_has() =>
        ProviderReceipts.LookupAsync(new ControlledProvider());

    [Fact]
    public Task Each_open_gives_the_line_of_the_leaderships_that_wrote_with_its_own_as_the_last_entry() =>
        ProviderLeaderships.LineAsync(new ControlledProvider());

    [Theory]
    [InlineData("commit")]
    [InlineData("save")]
    [InlineData("move")]
    public async Task A_session_whose_store_lost_what_it_saw_confirmed_can_neither_change_the_base_nor_take_its_leadership_back(string lost)
    {
        var provider = new ControlledProvider();
        ControlledProvider? standby = null;
        await ProviderLosses.LostTransactionAsync(provider, lost,
            () =>
            {
                standby = provider.Copy();
                return Task.CompletedTask;
            },
            _ =>
            {
                provider.FailOverTo(standby!);
                return Task.CompletedTask;
            });
    }

    // The tests of a call given up rely on these rules: the engine is caught when it makes a call beside one it still waits for,
    // and may make one beside a call whose token has fired.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_call_beside_one_that_has_not_returned_is_refused_until_the_token_of_that_one_has_fired(bool fired)
    {
        var provider = new ControlledProvider();
        await provider.OpenAsync(new byte[] { 1 }, AnyCatalog.Accepted, 0, CancellationToken.None);
        var held = new TaskCompletionSource();
        provider.LookingUp = _ => held.Task;
        using var token = new CancellationTokenSource();
        var lookup = provider.FindReceiptAsync(ProviderWrites.Admission(1).OperationId, token.Token).AsTask();
        if (fired)
        {
            await token.CancelAsync();
        }

        var beside = await Record.ExceptionAsync(() => provider.ConfirmLeadershipAsync(CancellationToken.None).AsTask());
        Assert.Equal(!fired, beside is not null);
        Assert.Equal(!fired, provider.CalledBesideAnother);
        Assert.Equal(1, provider.CallsOut);
        held.SetResult();
        await lookup;
        Assert.Equal(0, provider.CallsOut);
    }

    // As a store does, which gives the leadership only once the connection of every earlier commit has ended.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_commit_given_up_that_had_not_arrived_when_the_store_gave_the_leadership_again_never_does(bool toAnotherOpen)
    {
        var provider = new ControlledProvider();
        await provider.OpenAsync(new byte[] { 1 }, AnyCatalog.Accepted, 0, CancellationToken.None);
        var held = new TaskCompletionSource();
        provider.Committing = _ => held.Task;
        using var token = new CancellationTokenSource();
        var commit = CommitAsync(provider, 1, token.Token);
        await token.CancelAsync();
        provider.Committing = null;
        if (toAnotherOpen)
        {
            await provider.CloseAsync(CancellationToken.None);
            await provider.OpenAsync(null, AnyCatalog.Accepted, 1, CancellationToken.None);
        }
        else
        {
            Assert.True(await provider.ConfirmLeadershipAsync(CancellationToken.None));
        }

        held.SetResult();
        await Assert.ThrowsAsync<IOException>(() => commit);
        Assert.Empty(provider.Journal);
        Assert.Empty(provider.Receipts);
        await CommitAsync(provider, 2, CancellationToken.None);
        Assert.Single(provider.Journal);
    }

    private static Task CommitAsync(ControlledProvider provider, byte id, CancellationToken token) => provider.CommitAsync(
        0, 1, new byte[] { 1 }, new[] { ProviderWrites.Success(ProviderWrites.Admission(id)) }, ProgressReports.Ignored, token).AsTask();

    // Its session has no connection to lose, so the test gives it one: once a change is refused, the calls of the
    // leadership's connection fail until it is confirmed.
    [Theory]
    [InlineData("commit")]
    [InlineData("save")]
    [InlineData("move")]
    public async Task A_change_refused_as_its_connection_ended_reports_Unavailable_and_the_session_makes_it_once_it_leads(string change)
    {
        var provider = new ControlledProvider();
        await ProviderLosses.RefusedChangeAsync(provider, change, async send =>
        {
            Task Refuse() => Task.FromException(new LatticeException(LatticeErrorEnum.Unavailable, "Rolled back."));
            (provider.Committing, provider.Saving, provider.Moving) = (_ => Refuse(), (_, _) => Refuse(), _ => Refuse());
            try
            {
                await send();
            }
            finally
            {
                (provider.Committing, provider.Saving, provider.Moving) = (LosesLeadership, null, null);
                provider.Confirming = _ =>
                {
                    provider.Committing = null;
                    return Task.FromResult(true);
                };
            }
        });

        static Task LosesLeadership(CancellationToken token) =>
            Task.FromException(new LatticeException(LatticeErrorEnum.LeadershipLost, "The connection ended."));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_session_whose_move_lost_its_reply_leads_on_and_saves_the_next_checkpoint_whether_the_move_stands_or_not(bool stands)
    {
        var provider = new ControlledProvider();
        await ProviderLosses.UnheardMoveAsync(provider, async move =>
        {
            if (stands)
            {
                provider.Moved = () => throw LostReply();
            }
            else
            {
                provider.Moving = _ => Task.FromException(LostReply());
            }

            try
            {
                await move(CancellationToken.None);
            }
            finally
            {
                (provider.Moving, provider.Moved) = (null, null);
            }
        });

        static LatticeException LostReply() => new(LatticeErrorEnum.IndeterminateOutcome, "The reply of the move was lost.");
    }
}
