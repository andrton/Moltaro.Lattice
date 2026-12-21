namespace Moltaro.Lattice.AspNet.Identity.Tests.Users;

// A recovery code signs its user in once, whatever else happens at the time.
public sealed class RecoveryCodeTests
{
    [Fact(Skip = SkipReason.StoresNotImplemented)]
    public async Task Code_redeemed_by_two_units_of_work_at_once_works_for_one()
    {
        var validator = new ControlledValidator();
        await using var app = await IdentityApp.StartAsync(validator: validator);
        var userId = await app.AddUserAsync("ada");
        var codes = await GenerateAsync(app, userId);

        // Both have found the code before either of them saves.
        validator.GatherBeforeSaving(callers: 2);
        var results = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => Task.Run(async () =>
        {
            await using var scope = app.NewScope();
            var user = (await scope.Users.FindByIdAsync(userId))!;
            return await scope.Users.RedeemTwoFactorRecoveryCodeAsync(user, codes[0]);
        })));

        Assert.Single(results, result => result.Succeeded);

        await using var check = app.NewScope();
        var stored = (await check.Users.FindByIdAsync(userId))!;
        Assert.Equal(2, await check.Users.CountRecoveryCodesAsync(stored));
        Assert.False((await check.Users.RedeemTwoFactorRecoveryCodeAsync(stored, codes[0])).Succeeded);
    }

    // This unit of work redeems a code, and a validator refuses the user before the save. Another one
    // redeems a second code, which the list kept here still contains.
    [Theory(Skip = SkipReason.StoresNotImplemented)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Redemption_that_was_not_saved_does_not_bring_back_a_code_redeemed_meanwhile(bool readAgain)
    {
        var validator = new ControlledValidator();
        await using var app = await IdentityApp.StartAsync(validator: validator);
        var userId = await app.AddUserAsync("ada");
        var codes = await GenerateAsync(app, userId);

        await using var scope = app.NewScope();
        var user = (await scope.Users.FindByIdAsync(userId))!;
        await validator.RefuseAsync(() => scope.Users.RedeemTwoFactorRecoveryCodeAsync(user, codes[0]));

        await using (var other = app.NewScope())
        {
            var otherCopy = (await other.Users.FindByIdAsync(userId))!;
            Assert.True((await other.Users.RedeemTwoFactorRecoveryCodeAsync(otherCopy, codes[1])).Succeeded);
        }

        if (readAgain)
        {
            var newCopy = (await scope.Users.FindByIdAsync(userId))!;
            Assert.True((await scope.Users.UpdateAsync(newCopy)).Succeeded);
        }
        else
        {
            var result = await scope.Users.UpdateAsync(user);
            Assert.Equal(nameof(IdentityErrorDescriber.ConcurrencyFailure), Assert.Single(result.Errors).Code);

            // The failed save has dropped the kept list: a save with the current version does not write it.
            user.ConcurrencyStamp = app.StoredStamp(userId);
            Assert.True((await scope.Users.UpdateAsync(user)).Succeeded);
        }

        // The other redemption stands, and the refused one never happened.
        await using var check = app.NewScope();
        var stored = (await check.Users.FindByIdAsync(userId))!;
        Assert.False((await check.Users.RedeemTwoFactorRecoveryCodeAsync(stored, codes[1])).Succeeded);
        Assert.Equal(2, await check.Users.CountRecoveryCodesAsync(stored));
        Assert.True((await check.Users.RedeemTwoFactorRecoveryCodeAsync(stored, codes[0])).Succeeded);
    }

    private static async Task<List<string>> GenerateAsync(IdentityApp app, string userId)
    {
        await using var scope = app.NewScope();
        var user = (await scope.Users.FindByIdAsync(userId))!;
        return [.. (await scope.Users.GenerateNewTwoFactorRecoveryCodesAsync(user, 3))!];
    }
}
