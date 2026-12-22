using System.Buffers.Text;

namespace Moltaro.Lattice.AspNet.Identity.Tests.Users;

// A passkey is stored, read, changed and removed with its user through UserManager, as a login is.
// Its credential id belongs to one user: another user can neither take it over nor remove it.
public sealed class PasskeyTests
{
    // A sign count at both of its ends, null transports, an empty list and two, a name and none, and a
    // credential id of 1 byte and of 1,023, the longest that WebAuthn allows.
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

        // The key is the credential id as Base64Url text.
        Assert.NotNull(app.Database.Set(Passkeys.EntityName).Get(Base64Url.EncodeToString(passkey.CredentialId)));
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

    // Identity has no error for this case. The relational store finds a passkey by its credential id
    // alone and updates it whoever owns it. A text key longer than 64 bytes takes another form in the
    // index (docs/decisions/index-structures.md), so the longest credential id is a case of its own.
    [Theory(Skip = LatticeSpecificationTests.PasskeysNotImplemented)]
    [InlineData(16)]
    [InlineData(1_023)]
    public async Task Credential_id_of_another_user_stays_with_its_owner_and_the_save_is_a_duplicate_key(int credentialIdLength)
    {
        await using var app = await IdentityApp.StartAsync();
        var adaId = await app.AddUserAsync("ada");
        var graceId = await app.AddUserAsync("grace");
        var credentialId = Passkeys.CredentialId(credentialIdLength);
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

    // The second add finds the first one, kept for the same object, and changes it. It stays an add
    // of a new passkey: an update of the stored one would write over the passkey of another user.
    [Theory(Skip = LatticeSpecificationTests.PasskeysNotImplemented)]
    [InlineData(16)]
    [InlineData(1_023)]
    public async Task Credential_id_of_another_user_changed_again_before_the_save_stays_with_its_owner(int credentialIdLength)
    {
        var validator = new ControlledValidator();
        await using var app = await IdentityApp.StartAsync(validator: validator);
        var adaId = await app.AddUserAsync("ada");
        var graceId = await app.AddUserAsync("grace");
        var credentialId = Passkeys.CredentialId(credentialIdLength);
        var adas = Passkeys.New(credentialId, seed: 1);
        await Passkeys.StoreAsync(app, adaId, adas);
        await using var scope = app.NewScope();
        var grace = (await scope.Users.FindByIdAsync(graceId))!;
        await validator.RefuseAsync(() => scope.Users.AddOrUpdatePasskeyAsync(grace, Passkeys.New(credentialId, seed: 2, name: "Grace's")));

        var exception = await Assert.ThrowsAsync<LatticeException>(
            () => scope.Users.AddOrUpdatePasskeyAsync(grace, Passkeys.New(credentialId, seed: 2, signCount: 8, name: "Renamed")));

        Assert.Equal(LatticeErrorEnum.DuplicateKey, exception.Error);
        Passkeys.AssertEqual(adas, await Passkeys.StoredAsync(app, adaId, credentialId));
        Assert.Equal(0, Passkeys.Count(app, graceId));
    }

    // The other order: the passkey was free when it was kept as new, and another user took it before
    // the save. Changed again, it is still an add, and the save is refused.
    [Fact(Skip = LatticeSpecificationTests.PasskeysNotImplemented)]
    public async Task Passkey_kept_as_new_and_changed_again_is_not_written_over_one_another_user_stored_meanwhile()
    {
        var validator = new ControlledValidator();
        await using var app = await IdentityApp.StartAsync(validator: validator);
        var adaId = await app.AddUserAsync("ada");
        var graceId = await app.AddUserAsync("grace");
        var credentialId = Passkeys.CredentialId(16);
        await using var scope = app.NewScope();
        var ada = (await scope.Users.FindByIdAsync(adaId))!;
        await validator.RefuseAsync(() => scope.Users.AddOrUpdatePasskeyAsync(ada, Passkeys.New(credentialId, seed: 1)));
        await validator.RefuseAsync(() => scope.Users.AddOrUpdatePasskeyAsync(ada, Passkeys.New(credentialId, seed: 1, signCount: 8, name: "Renamed")));
        var graces = Passkeys.New(credentialId, seed: 2, transports: ["ble"], name: "Grace's");
        await Passkeys.StoreAsync(app, graceId, graces);

        var exception = await Assert.ThrowsAsync<LatticeException>(() => scope.Users.UpdateAsync(ada));

        Assert.Equal(LatticeErrorEnum.DuplicateKey, exception.Error);
        Passkeys.AssertEqual(graces, await Passkeys.StoredAsync(app, graceId, credentialId));
        Assert.Equal(0, Passkeys.Count(app, adaId));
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

    // The removal sees the add kept before it, and takes it back.
    [Fact(Skip = LatticeSpecificationTests.PasskeysNotImplemented)]
    public async Task Passkey_added_without_a_save_and_then_removed_is_not_stored()
    {
        var validator = new ControlledValidator();
        await using var app = await IdentityApp.StartAsync(validator: validator);
        var userId = await app.AddUserAsync("ada");
        await using var scope = app.NewScope();
        var user = (await scope.Users.FindByIdAsync(userId))!;
        var passkey = Passkeys.New(Passkeys.CredentialId(16));
        await validator.RefuseAsync(() => scope.Users.AddOrUpdatePasskeyAsync(user, passkey));

        Assert.True((await scope.Users.RemovePasskeyAsync(user, passkey.CredentialId)).Succeeded);
        Assert.Equal(0, Passkeys.Count(app, userId));

        Assert.True((await scope.Users.UpdateAsync(user)).Succeeded);
        Assert.Equal(0, Passkeys.Count(app, userId));
    }

    // As if the removal had not happened: the stored passkey is updated by the rule of an update.
    [Fact(Skip = LatticeSpecificationTests.PasskeysNotImplemented)]
    public async Task Passkey_removed_and_added_again_before_the_save_is_updated_as_stored()
    {
        var validator = new ControlledValidator();
        await using var app = await IdentityApp.StartAsync(validator: validator);
        var userId = await app.AddUserAsync("ada");
        var credentialId = Passkeys.CredentialId(16);
        var original = Passkeys.New(credentialId, seed: 1, signCount: 7, transports: ["usb", "nfc"], name: "Laptop");
        await Passkeys.StoreAsync(app, userId, original);
        await using var scope = app.NewScope();
        var user = (await scope.Users.FindByIdAsync(userId))!;

        await validator.RefuseAsync(() => scope.Users.RemovePasskeyAsync(user, credentialId));
        var changed = Passkeys.New(credentialId, seed: 2, signCount: 8, transports: ["ble"], name: "Work laptop");
        Assert.True((await scope.Users.AddOrUpdatePasskeyAsync(user, changed)).Succeeded);

        Passkeys.AssertEqual(Passkeys.Updated(original, changed), await Passkeys.StoredAsync(app, userId, credentialId));
        Assert.Equal(1, Passkeys.Count(app, userId));
    }
}
