using Moltaro.Lattice.Access;
using Account = Moltaro.Lattice.Engine.Tests.Engine.Persistence.Checkpoints.Probes.LedgerSchema.Account;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Checkpoints.Probes;

// A fuzzy base can hold one value of a unique index twice: an account copied before it gave the value
// away and another copied after it took the value. The journal after the position resolves it, so a
// reopen reports no violation, and a real violation after the reopen is still refused.
public sealed class UniqueAcrossTheBaseProbes
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_unique_value_the_base_holds_twice_only_in_passing_reopens_and_a_real_violation_is_still_refused(bool moveFails)
    {
        var provider = new ControlledProvider();
        await using (var master = await CheckpointMaster.OpenAsync(provider, LedgerSchema.Schema, batchRoots: 1))
        {
            var accounts = master.Set<Account>();
            await accounts.InsertAsync(new Account { Id = "ada", Email = "x@mail", Note = "1" });
            await accounts.InsertAsync(new Account { Id = "grace", Email = "y@mail", Note = "1" });
            await master.CheckpointAsync();
            await accounts.ReplaceAsync(new Account { Id = "ada", Email = "x@mail", Note = "2" });
            await accounts.ReplaceAsync(new Account { Id = "grace", Email = "y@mail", Note = "2" });

            // The first save holds Ada with x; then x passes from Ada to Grace, and Grace is copied with it.
            var first = provider.Saves.Count;
            provider.Saving = async (saves, token) =>
            {
                if (saves == first)
                {
                    await accounts.ReplaceAsync(new Account { Id = "ada", Email = "z@mail", Note = "3" }, token);
                    await accounts.ReplaceAsync(new Account { Id = "grace", Email = "X@MAIL", Note = "3" }, token);
                }
            };
            provider.Moving = moveFails
                ? _ => throw new LatticeException(LatticeErrorEnum.Unavailable, "The move failed.")
                : null;

            if (moveFails)
            {
                await Assert.ThrowsAsync<LatticeException>(() => master.CheckpointAsync());
            }
            else
            {
                await master.CheckpointAsync();
            }

            provider.Saving = null;
            provider.Moving = null;
        }

        await using var reopened = await CheckpointMaster.ReopenAsync(provider);
        var reopenedAccounts = reopened.Set<Account>();
        var byEmail = reopenedAccounts.Index("ByEmail");
        Assert.Equal("grace", Assert.Single(byEmail.Find(IndexKey.Equal("x@mail"))).Id);
        Assert.Equal("ada", Assert.Single(byEmail.Find(IndexKey.Equal("z@mail"))).Id);
        Assert.Empty(byEmail.Find(IndexKey.Equal("y@mail")));

        var refusal = await Assert.ThrowsAsync<LatticeException>(() =>
            reopenedAccounts.InsertAsync(new Account { Id = "linus", Email = "Z@mail", Note = "" }).AsTask());
        Assert.Equal(LatticeErrorEnum.UniqueConstraintViolation, refusal.Error);
    }
}
