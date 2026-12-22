namespace Moltaro.Lattice.AspNet.Identity.Tests.Users;

// A passkey is stored, read, changed and removed with its user through UserManager, as a login is.
// Its credential id belongs to one user: another user can neither take it over nor remove it.
public sealed class PasskeyTests
{
    // A sign count at both of its ends, no transports, none and two, a name and none, and a credential id
    // of 1 byte and of 1,023, the longest that WebAuthn allows.
    public static TheoryData<int, uint, string[]?, string?> Forms => new()
    {
        { 1, 0, null, null },
        { 1_023, uint.MaxValue, [], "Laptop" },
        { 16, 42, ["usb", "nfc"], "Phone" },
    };

    [Theory(Skip = LatticeSpecificationTests.PasskeysNotImplemented)]
    [MemberData(nameof(Forms))]
    public async Task Passkey_read_back_equals_the_one_stored(int credentialIdLength, uint signCount, string[]? transports, string? name)
    {
        await using var app = await IdentityApp.StartAsync();
        var userId = await app.AddUserAsync("ada");
        var passkey = Passkeys.New(Passkeys.CredentialId(credentialIdLength), signCount: signCount, transports: transports, name: name);

        await Passkeys.StoreAsync(app, userId, passkey);

        await using var scope = app.NewScope();
        var user = (await scope.Users.FindByIdAsync(userId))!;
        Passkeys.AssertEqual(passkey, await scope.Users.GetPasskeyAsync(user, passkey.CredentialId));
        Passkeys.AssertEqual(passkey, Assert.Single(await scope.Users.GetPasskeysAsync(user)));
    }

    [Fact(Skip = LatticeSpecificationTests.PasskeysNotImplemented)]
    public async Task Update_changes_the_name_the_sign_count_and_two_flags_and_keeps_every_other_field()
    {
        await using var app = await IdentityApp.StartAsync();
        var userId = await app.AddUserAsync("ada");
        var credentialId = Passkeys.CredentialId(16);
        var original = Passkeys.New(credentialId, seed: 1, signCount: 7, transports: ["usb", "nfc"], name: "Laptop");
        await Passkeys.StoreAsync(app, userId, original);

        // The same credential id with every other field changed, in a later unit of work.
        var changed = Passkeys.New(credentialId, seed: 2, signCount: 8, transports: ["ble"], name: "Work laptop");
        await Passkeys.StoreAsync(app, userId, changed);

        var expected = new UserPasskeyInfo(
            credentialId,
            original.PublicKey,
            original.CreatedAt,
            changed.SignCount,
            original.Transports,
            changed.IsUserVerified,
            original.IsBackupEligible,
            changed.IsBackedUp,
            original.AttestationObject,
            original.ClientDataJson)
        {
            Name = changed.Name,
        };
        Passkeys.AssertEqual(expected, await Passkeys.StoredAsync(app, userId, credentialId));
        Assert.Equal(1, Passkeys.Count(app, userId));
    }

    [Fact(Skip = LatticeSpecificationTests.PasskeysNotImplemented)]
    public async Task Credential_id_finds_its_user_and_an_unknown_one_finds_nobody()
    {
        await using var app = await IdentityApp.StartAsync();
        var userId = await app.AddUserAsync("ada");
        await Passkeys.StoreAsync(app, userId, Passkeys.New(Passkeys.CredentialId(16)));
        await using var scope = app.NewScope();

        Assert.Equal(userId, (await scope.Users.FindByPasskeyIdAsync(Passkeys.CredentialId(16)))?.Id);
        Assert.Null(await scope.Users.FindByPasskeyIdAsync(Passkeys.CredentialId(16, seed: 2)));
    }

    [Fact(Skip = LatticeSpecificationTests.PasskeysNotImplemented)]
    public async Task Passkey_of_another_user_is_not_found_for_this_one()
    {
        await using var app = await IdentityApp.StartAsync();
        var adaId = await app.AddUserAsync("ada");
        var graceId = await app.AddUserAsync("grace");
        var credentialId = Passkeys.CredentialId(16);
        await Passkeys.StoreAsync(app, adaId, Passkeys.New(credentialId));

        Assert.Null(await Passkeys.StoredAsync(app, graceId, credentialId));
    }

    // Identity has no error for this case, and the relational store would give the passkey to the second user.
    [Fact(Skip = LatticeSpecificationTests.PasskeysNotImplemented)]
    public async Task Credential_id_of_another_user_stays_with_its_owner_and_the_save_is_a_duplicate_key()
    {
        await using var app = await IdentityApp.StartAsync();
        var adaId = await app.AddUserAsync("ada");
        var graceId = await app.AddUserAsync("grace");
        var credentialId = Passkeys.CredentialId(16);
        var adas = Passkeys.New(credentialId, seed: 1);
        await Passkeys.StoreAsync(app, adaId, adas);
        await using var scope = app.NewScope();
        var grace = (await scope.Users.FindByIdAsync(graceId))!;

        var exception = await Assert.ThrowsAsync<LatticeException>(
            () => scope.Users.AddOrUpdatePasskeyAsync(grace, Passkeys.New(credentialId, seed: 2, signCount: 8, transports: ["ble"], name: "Grace's")));

        Assert.Equal(LatticeErrorEnum.DuplicateKey, exception.Error);
        Passkeys.AssertEqual(adas, await Passkeys.StoredAsync(app, adaId, credentialId));
        Assert.Equal(adaId, (await scope.Users.FindByPasskeyIdAsync(credentialId))?.Id);
        Assert.Equal(0, Passkeys.Count(app, graceId));

        // The refused change is not kept for a later save.
        Assert.True((await scope.Users.UpdateAsync(grace)).Succeeded);
        Assert.Equal(0, Passkeys.Count(app, graceId));
        Passkeys.AssertEqual(adas, await Passkeys.StoredAsync(app, adaId, credentialId));
    }

    [Fact(Skip = LatticeSpecificationTests.PasskeysNotImplemented)]
    public async Task Credential_id_of_another_user_is_not_removed()
    {
        await using var app = await IdentityApp.StartAsync();
        var adaId = await app.AddUserAsync("ada");
        var graceId = await app.AddUserAsync("grace");
        var credentialId = Passkeys.CredentialId(16);
        var adas = Passkeys.New(credentialId);
        await Passkeys.StoreAsync(app, adaId, adas);
        await using var scope = app.NewScope();
        var grace = (await scope.Users.FindByIdAsync(graceId))!;

        Assert.True((await scope.Users.RemovePasskeyAsync(grace, credentialId)).Succeeded);

        Passkeys.AssertEqual(adas, await Passkeys.StoredAsync(app, adaId, credentialId));
    }

    // A passkey is kept with its user object until that object is saved. The lookup by credential id
    // for that object sees it; the list of the user and the search without a user read the database.
    [Fact(Skip = LatticeSpecificationTests.PasskeysNotImplemented)]
    public async Task Passkey_a_validator_refused_is_found_for_its_object_and_stored_by_the_next_save()
    {
        var validator = new ControlledValidator();
        await using var app = await IdentityApp.StartAsync(validator: validator);
        var userId = await app.AddUserAsync("ada");
        await using var scope = app.NewScope();
        var user = (await scope.Users.FindByIdAsync(userId))!;
        var passkey = Passkeys.New(Passkeys.CredentialId(16));

        await validator.RefuseAsync(() => scope.Users.AddOrUpdatePasskeyAsync(user, passkey));

        Passkeys.AssertEqual(passkey, await scope.Users.GetPasskeyAsync(user, passkey.CredentialId));
        Assert.Empty(await scope.Users.GetPasskeysAsync(user));
        Assert.Null(await scope.Users.FindByPasskeyIdAsync(passkey.CredentialId));
        Assert.Equal(0, Passkeys.Count(app, userId));

        Assert.True((await scope.Users.UpdateAsync(user)).Succeeded);
        Passkeys.AssertEqual(passkey, await Passkeys.StoredAsync(app, userId, passkey.CredentialId));
    }

    [Fact(Skip = LatticeSpecificationTests.PasskeysNotImplemented)]
    public async Task Passkey_removed_and_added_again_before_the_save_stays_stored()
    {
        var validator = new ControlledValidator();
        await using var app = await IdentityApp.StartAsync(validator: validator);
        var userId = await app.AddUserAsync("ada");
        var passkey = Passkeys.New(Passkeys.CredentialId(16));
        await Passkeys.StoreAsync(app, userId, passkey);
        await using var scope = app.NewScope();
        var user = (await scope.Users.FindByIdAsync(userId))!;

        await validator.RefuseAsync(() => scope.Users.RemovePasskeyAsync(user, passkey.CredentialId));
        Assert.True((await scope.Users.AddOrUpdatePasskeyAsync(user, passkey)).Succeeded);

        Passkeys.AssertEqual(passkey, await Passkeys.StoredAsync(app, userId, passkey.CredentialId));
    }
}
