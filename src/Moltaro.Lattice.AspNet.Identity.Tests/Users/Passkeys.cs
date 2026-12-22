namespace Moltaro.Lattice.AspNet.Identity.Tests.Users;

// Passkeys as an application receives them from its WebAuthn code, stored and read as it does it,
// and compared field by field.
internal static class Passkeys
{
    public const string EntityName = "IdentityUserPasskey";

    // A credential id of the given length; the seed tells two of one length apart.
    public static byte[] CredentialId(int length, byte seed = 1) =>
        [.. Enumerable.Range(0, length).Select(position => (byte)(seed + position))];

    // A passkey whose public key, creation time, flags, attestation object and client data differ from
    // those of a passkey with another seed. The other fields are the parameters.
    public static UserPasskeyInfo New(
        byte[] credentialId,
        byte seed = 1,
        uint signCount = 7,
        string[]? transports = null,
        string? name = "Laptop") =>
        new(
            credentialId,
            publicKey: [seed, 0xa5, 0x01, 0x02, 0x03, 0x26],
            createdAt: new DateTimeOffset(2026, 12, 1, 10, 30, 15, TimeSpan.FromHours(seed)).AddTicks(seed),
            signCount,
            transports,
            isUserVerified: seed % 2 == 1,
            isBackupEligible: seed % 2 == 1,
            isBackedUp: seed % 2 == 0,
            attestationObject: [seed, 0xa3, 0x63, 0x66, 0x6d, 0x74],
            clientDataJson: [seed, 0x7b, 0x7d])
        {
            Name = name,
        };

    // What an update of a stored passkey leaves: the name, the sign count and the flags of verification
    // and backup from the change, every other field as it was stored.
    public static UserPasskeyInfo Updated(UserPasskeyInfo stored, UserPasskeyInfo change) =>
        new(
            stored.CredentialId,
            stored.PublicKey,
            stored.CreatedAt,
            change.SignCount,
            stored.Transports,
            change.IsUserVerified,
            stored.IsBackupEligible,
            change.IsBackedUp,
            stored.AttestationObject,
            stored.ClientDataJson)
        {
            Name = change.Name,
        };

    // Adds a passkey to a stored user in a unit of work of its own.
    public static Task StoreAsync(IdentityApp app, string userId, UserPasskeyInfo passkey) =>
        app.OnMasterAsync(async scope =>
        {
            var user = (await scope.Users.FindByIdAsync(userId))!;
            Assert.True((await scope.Users.AddOrUpdatePasskeyAsync(user, passkey)).Succeeded);
        });

    // The passkey of a user as another unit of work reads it, or null.
    public static async Task<UserPasskeyInfo?> StoredAsync(IdentityApp app, string userId, byte[] credentialId)
    {
        await using var scope = app.NewScope();
        var user = (await scope.Users.FindByIdAsync(userId))!;
        return await scope.Users.GetPasskeyAsync(user, credentialId);
    }

    public static int Count(IdentityApp app, string userId) => app.Count(EntityName, "ByUser", userId);

    public static void AssertEqual(UserPasskeyInfo expected, UserPasskeyInfo? actual)
    {
        Assert.NotNull(actual);
        Assert.Equal(expected.CredentialId, actual.CredentialId);
        Assert.Equal(expected.PublicKey, actual.PublicKey);
        Assert.Equal(expected.Name, actual.Name);
        Assert.Equal(expected.SignCount, actual.SignCount);
        Assert.Equal(expected.IsUserVerified, actual.IsUserVerified);
        Assert.Equal(expected.IsBackupEligible, actual.IsBackupEligible);
        Assert.Equal(expected.IsBackedUp, actual.IsBackedUp);
        Assert.Equal(expected.AttestationObject, actual.AttestationObject);
        Assert.Equal(expected.ClientDataJson, actual.ClientDataJson);

        // The same instant, read in UTC: the database keeps a DateTimeOffset as UTC ticks and returns it
        // with offset zero (docs/decisions/schema-and-types.md).
        Assert.Equal(expected.CreatedAt, actual.CreatedAt);
        Assert.Equal(TimeSpan.Zero, actual.CreatedAt.Offset);

        // Null and an empty list are two different answers of the browser.
        Assert.Equal(expected.Transports, actual.Transports);
    }
}
