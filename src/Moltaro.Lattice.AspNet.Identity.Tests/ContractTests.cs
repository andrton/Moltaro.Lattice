using System.Text.Json.Nodes;
using Moltaro.Lattice.Access;

namespace Moltaro.Lattice.AspNet.Identity.Tests;

// The default declaration of the Identity data, the check of a schema the application
// supplies, and the registration of the stores.
public sealed class ContractTests
{
    [Fact]
    public void Default_descriptor_declares_the_identity_entity_types()
    {
        var schema = LatticeSchema.Compile(LatticeIdentitySchema.CreateDescriptor<IdentityUser, IdentityRole>());

        Assert.Equal(
            [
                "IdentityUser", "IdentityRole", "IdentityUserRole", "IdentityUserClaim",
                "IdentityUserLogin", "IdentityUserToken", "IdentityRoleClaim", "IdentityUserPasskey",
            ],
            schema.EntityTypes.Select(entityType => entityType.Name));

        // The user and the role are bound to classes; the rest are records.
        Assert.True(schema.TryGetEntityType(typeof(IdentityUser), out var user));
        Assert.True(schema.TryGetEntityType(typeof(IdentityRole), out _));
        Assert.Equal(2, schema.EntityTypes.Count(entityType => entityType.ClrTypeName is not null));

        // What must be unique is the primary key or a unique index, and the database keeps it.
        Assert.Equal(
            [
                "IdentityUser (Id)", "IdentityRole (Id)", "IdentityUserRole (UserId, RoleId)", "IdentityUserClaim (Id)",
                "IdentityUserLogin (LoginProvider, ProviderKey)", "IdentityUserToken (UserId, LoginProvider, Name)", "IdentityRoleClaim (Id)",
                "IdentityUserPasskey (CredentialId)",
            ],
            schema.EntityTypes.Select(entityType => $"{entityType.Name} ({string.Join(", ", entityType.PrimaryKey.Select(field => field.Name))})"));
        Assert.Equal(
            ["IdentityUser.ByNormalizedUserName", "IdentityRole.ByNormalizedName"],
            schema.EntityTypes.SelectMany(entityType => entityType.Indexes
                .Where(index => index.IsUnique)
                .Select(index => $"{entityType.Name}.{index.Name}")));

        // An email may be shared unless the application decides otherwise.
        Assert.True(user.TryGetIndex("ByNormalizedEmail", out var byEmail));
        Assert.False(byEmail.IsUnique);

        // The other lookups have an index each.
        Assert.Equal(
            [
                "IdentityUserRole.ByUser (UserId)", "IdentityUserRole.ByRole (RoleId)",
                "IdentityUserClaim.ByUser (UserId)", "IdentityUserClaim.ByClaim (ClaimType, ClaimValue)",
                "IdentityUserLogin.ByUser (UserId)", "IdentityUserToken.ByUser (UserId)", "IdentityRoleClaim.ByRole (RoleId)",
                "IdentityUserPasskey.ByUser (UserId)",
            ],
            schema.EntityTypes.Where(entityType => entityType.ClrTypeName is null).SelectMany(entityType => entityType.Indexes
                .Select(index => $"{entityType.Name}.{index.Name} ({string.Join(", ", index.Parts.Select(part => part.Field.Name))})")));

        // A passkey holds what WebAuthn gives for it. Its credential id is Base64Url text, because a
        // Binary field cannot be a key.
        Assert.True(schema.TryGetEntityType("IdentityUserPasskey", out var passkey));
        Assert.Equal(
            [
                "CredentialId String", "UserId String", "PublicKey Binary", "Name String?", "CreatedAt DateTimeOffset",
                "SignCount UInt32", "Transports List?", "IsUserVerified Boolean", "IsBackupEligible Boolean",
                "IsBackedUp Boolean", "AttestationObject Binary", "ClientDataJson Binary",
            ],
            passkey.Fields.Select(field => $"{field.Name} {field.Declaration.Type}{(field.Declaration.IsNullable ? "?" : "")}"));
        Assert.True(passkey.TryGetField("Transports", out var transports));
        Assert.Equal(LatticeFieldTypeEnum.String, transports.Declaration.Element!.Type);
        Assert.False(transports.Declaration.Element.IsNullable);

        // The database refuses a save of an outdated user or role.
        Assert.Equal(
            ["IdentityUser.ConcurrencyStamp", "IdentityRole.ConcurrencyStamp"],
            schema.EntityTypes.Where(entityType => entityType.Version is not null).Select(entityType => $"{entityType.Name}.{entityType.Version!.Name}"));

        LatticeIdentitySchema.Validate<IdentityUser, IdentityRole>(schema);
    }

    [Fact]
    public void Default_descriptor_can_be_bound_to_the_application_classes()
    {
        var schema = LatticeSchema.Compile(LatticeIdentitySchema.CreateDescriptor<AppUser, AppRole>());

        Assert.True(schema.TryGetEntityType(typeof(AppUser), out var user));
        Assert.True(schema.TryGetEntityType(typeof(AppRole), out var role));
        Assert.Equal("IdentityUser", user.Name);
        Assert.Equal("IdentityRole", role.Name);
        LatticeIdentitySchema.Validate<AppUser, AppRole>(schema);

        // The default declares the standard fields only. A property the class adds is not
        // stored until the application declares a field for it in its own copy.
        Assert.False(user.TryGetField(nameof(AppUser.DisplayName), out _));

        // The schema is for these classes, not for others.
        ExpectInvalid(() => LatticeIdentitySchema.Validate<IdentityUser, IdentityRole>(schema), "Microsoft.AspNetCore.Identity.IdentityUser");
    }

    [Fact]
    public async Task Application_supplies_its_own_schema_with_its_own_fields_and_entity_types()
    {
        // app.schema.json: the default declaration, edited by the application.
        var schema = AppSchema.Compiled;
        LatticeIdentitySchema.Validate<AppUser, AppRole>(schema);

        await using var database = await LatticeDatabase.OpenAsync(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            Schema = schema,
        });

        // The entity types carry the application's names and the application's fields ...
        var users = database.Set<AppUser>();
        Assert.Equal("User", users.EntityType.Name);
        Assert.True(users.EntityType.TryGetField(nameof(AppUser.DisplayName), out _));
        Assert.Equal("ByTenant", users.Index("ByTenant").Definition.Name);
        Assert.Equal("Role", database.Set<AppRole>().EntityType.Name);

        // ... and stand next to the application's own data in one database.
        var tenants = database.Set("Tenant");
        await tenants.InsertAsync(new LatticeRecord(tenants.EntityType) { ["Id"] = 1L, ["Name"] = "acme" });
        Assert.NotNull(tenants.Get(1L));
    }

    [Fact]
    public void Schema_that_lacks_what_the_stores_need_is_refused_with_a_list()
    {
        // An entity type is gone.
        ExpectInvalid(
            () => Validate(tables => tables.Remove(tables.Table("IdentityUserToken"))),
            "entity type 'IdentityUserToken' is missing");

        // A field is gone, or is declared differently.
        ExpectInvalid(
            () => Validate(tables => tables.Table("User")["Fields"]!.AsArray().Remove(tables.Table("User").Named("Fields", "PhoneNumber"))),
            "field 'User.PhoneNumber' is missing");
        ExpectInvalid(
            () => Validate(tables => tables.Table("IdentityUserClaim").Named("Fields", "ClaimValue")["Type"] = "Int32"),
            "field 'IdentityUserClaim.ClaimValue' must be a nullable String");

        // An index is gone, covers other fields, or no longer keeps values unique.
        ExpectInvalid(
            () => Validate(tables => tables.Table("IdentityUserClaim")["Indexes"]!.AsArray().Remove(tables.Table("IdentityUserClaim").Named("Indexes", "ByClaim"))),
            "index 'IdentityUserClaim.ByClaim' on (ClaimType, ClaimValue) is missing");
        ExpectInvalid(
            () => Validate(tables => tables.Table("IdentityUserClaim").Named("Indexes", "ByClaim")["Fields"] = new JsonArray(4, 3)),
            "index 'IdentityUserClaim.ByClaim' must be on (ClaimType, ClaimValue)");
        ExpectInvalid(
            () => Validate(tables => tables.Table("User").Named("Indexes", "ByNormalizedUserName")["Unique"] = false),
            "index 'User.ByNormalizedUserName' must be unique");

        // Everything found is reported at once.
        var exception = ExpectInvalid(
            () => Validate(tables =>
            {
                tables.Remove(tables.Table("IdentityRoleClaim"));
                tables.Table("Role").Named("Indexes", "ByNormalizedName")["Unique"] = false;
            }),
            "entity type 'IdentityRoleClaim' is missing");
        Assert.Contains("index 'Role.ByNormalizedName' must be unique", exception.Message);
    }

    [Fact]
    public void Application_may_make_the_schema_stricter()
    {
        // For example one account per email address.
        var schema = AppSchema.CompileWith(tables => tables.Table("User").Named("Indexes", "ByNormalizedEmail")["Unique"] = true);

        LatticeIdentitySchema.Validate<AppUser, AppRole>(schema);
    }

    [Fact]
    public async Task Stores_are_registered_and_report_what_they_will_support()
    {
        await using var app = await IdentityApp.StartAsync();
        await using var scope = app.NewScope();
        var users = scope.Users;

        Assert.True(users.SupportsUserPassword);
        Assert.True(users.SupportsUserEmail);
        Assert.True(users.SupportsUserPhoneNumber);
        Assert.True(users.SupportsUserSecurityStamp);
        Assert.True(users.SupportsUserLockout);
        Assert.True(users.SupportsUserTwoFactor);
        Assert.True(users.SupportsUserRole);
        Assert.True(users.SupportsUserClaim);
        Assert.True(users.SupportsUserLogin);
        Assert.True(users.SupportsUserAuthenticationTokens);
        Assert.True(users.SupportsUserAuthenticatorKey);
        Assert.True(users.SupportsUserTwoFactorRecoveryCodes);
        Assert.True(users.SupportsUserPasskey);
        Assert.True(users.SupportsQueryableUsers);
        Assert.True(scope.Roles.SupportsRoleClaims);
        Assert.True(scope.Roles.SupportsQueryableRoles);
    }

    [Fact]
    public async Task Stores_can_use_a_named_database()
    {
        await using var database = await LatticeDatabase.OpenAsync(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            Schema = AppSchema.Compiled,
        });

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddKeyedSingleton("identity", database);
        services.AddIdentityCore<AppUser>().AddRoles<AppRole>().AddLatticeStores("identity");
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();

        Assert.NotNull(scope.ServiceProvider.GetRequiredService<IUserStore<AppUser>>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<IRoleStore<AppRole>>());
    }

    [Fact]
    public async Task Stores_refuse_a_database_whose_schema_cannot_hold_the_identity_data()
    {
        await using var database = await LatticeDatabase.OpenAsync(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            Schema = AppSchema.CompileWith(tables => tables.Remove(tables.Table("IdentityUserLogin"))),
        });

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(database);
        services.AddIdentityCore<AppUser>().AddRoles<AppRole>().AddLatticeStores();
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();

        // The mistake is reported when the store is asked for, not when data is half written.
        ExpectInvalid(() => scope.ServiceProvider.GetRequiredService<IUserStore<AppUser>>(), "entity type 'IdentityUserLogin' is missing");
        ExpectInvalid(() => scope.ServiceProvider.GetRequiredService<IRoleStore<AppRole>>(), "entity type 'IdentityUserLogin' is missing");
    }

    [Fact]
    public void Only_string_keys_are_supported()
    {
        var services = new ServiceCollection();

        Assert.Throws<InvalidOperationException>(() => services.AddIdentityCore<IdentityUser<Guid>>().AddLatticeStores());
    }

    [Fact]
    public void Identity_requires_the_entire_key_to_be_the_Id_field()
    {
        var schema = AppSchema.CompileWith(tables => tables.Table("User")["PrimaryKey"] = new JsonArray(1, 15));

        ExpectInvalid(() => LatticeIdentitySchema.Validate<AppUser, AppRole>(schema), "primary key of 'User'");
    }

    private static void Validate(Action<JsonArray> mistake) =>
        LatticeIdentitySchema.Validate<AppUser, AppRole>(AppSchema.CompileWith(mistake));

    private static LatticeException ExpectInvalid(Action action, string expectedProblem)
    {
        var exception = Assert.Throws<LatticeException>(action);
        Assert.Equal(LatticeErrorEnum.InvalidSchema, exception.Error);
        Assert.Contains(expectedProblem, exception.Message);
        return exception;
    }
}
