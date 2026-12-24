using Moltaro.Lattice.TestSupport.Persistence;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence;

// The test provider keeps what the shared provider suite states of the journal, of the check of the stored catalog, of
// the line of leaderships and of a store that lost what a session saw confirmed, so that tests of the engine that rely on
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
