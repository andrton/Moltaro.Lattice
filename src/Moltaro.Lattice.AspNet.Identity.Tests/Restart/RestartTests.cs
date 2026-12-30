using Moltaro.Lattice.AspNet.Identity.Tests.Users;
using Moltaro.Lattice.PostgreSql;
using Moltaro.Lattice.TestSupport.Lanes;
using Moltaro.Lattice.TestSupport.Replication;
using Npgsql;

namespace Moltaro.Lattice.AspNet.Identity.Tests.Restart;

// The application stops and starts again on a durable master. What Identity stored for a user is
// there, and the user signs in with it. The store of the provider is a PostgreSQL schema of this
// test alone, dropped at its end.
public sealed class RestartTests
{
    private const string Password = "Correct-Horse-9";

    private static readonly UserLoginInfo Login = new("github", "42", "GitHub");

    [PostgreSqlFact]
    public async Task User_signs_in_with_what_it_had_after_the_master_was_opened_again()
    {
        var schemaName = $"identity_{Guid.NewGuid():N}";
        var provider = new LatticePostgreSqlProvider(PostgreSqlLane.ConnectionString!, schemaName);
        var passkey = Passkeys.New(Passkeys.CredentialId(16));
        try
        {
            string userId;
            List<string> codes;
            await using (var app = await IdentityApp.StartAsync(provider: provider))
            {
                await app.AddRoleAsync(UserParts.Role);
                await using var scope = app.NewScope();
                var user = new AppUser { UserName = "ada" };
                Assert.True((await scope.Users.CreateAsync(user, Password)).Succeeded);
                Assert.True((await scope.Users.AddToRoleAsync(user, UserParts.Role)).Succeeded);
                Assert.True((await scope.Users.AddLoginAsync(user, Login)).Succeeded);
                codes = [.. (await scope.Users.GenerateNewTwoFactorRecoveryCodesAsync(user, 3))!];
                Assert.True((await scope.Users.AddOrUpdatePasskeyAsync(user, passkey)).Succeeded);
                userId = user.Id;
            }

            // The first master and the services of the application are closed. A new master opens the same store.
            await using var reopened = await IdentityApp.StartAsync(provider: provider);
            await using var later = reopened.NewScope();
            var stored = (await later.Users.FindByNameAsync("ada"))!;

            Assert.True((await later.SignIn.CheckPasswordSignInAsync(stored, Password, lockoutOnFailure: false)).Succeeded);
            Assert.Equal(userId, (await later.Users.FindByLoginAsync(Login.LoginProvider, Login.ProviderKey))?.Id);
            Assert.Equal(userId, (await later.Users.FindByPasskeyIdAsync(passkey.CredentialId))?.Id);
            Passkeys.AssertEqual(passkey, await later.Users.GetPasskeyAsync(stored, passkey.CredentialId));
            Assert.True(await later.Users.IsInRoleAsync(stored, UserParts.Role));

            // A recovery code works once.
            Assert.True((await later.Users.RedeemTwoFactorRecoveryCodeAsync(stored, codes[0])).Succeeded);
            Assert.False((await later.Users.RedeemTwoFactorRecoveryCodeAsync(stored, codes[0])).Succeeded);
        }
        finally
        {
            await DropAsync(schemaName);
        }
    }

    private static async Task DropAsync(string schemaName)
    {
        await using var connection = new NpgsqlConnection(PostgreSqlLane.ConnectionString);
        await SystemPort.AskAsync(() => connection.OpenAsync());
        await using var drop = new NpgsqlCommand($"DROP SCHEMA IF EXISTS {schemaName} CASCADE", connection);
        await drop.ExecuteNonQueryAsync();
    }
}
