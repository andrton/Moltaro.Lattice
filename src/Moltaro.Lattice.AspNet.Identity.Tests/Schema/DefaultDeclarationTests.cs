using System.Text.Json.Nodes;

namespace Moltaro.Lattice.AspNet.Identity.Tests.Schema;

// The default declaration of the Identity data: what it declares, the form of its descriptor, and the
// classes it can be bound to.
public sealed class DefaultDeclarationTests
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
    public void Default_descriptor_lists_entity_types_and_gives_every_index_an_identity()
    {
        var json = LatticeIdentitySchema.CreateDescriptor<IdentityUser, IdentityRole>();
        var descriptor = JsonNode.Parse(json)!;

        Assert.Null(descriptor["Tables"]);

        // The identity of every index, as the descriptor declares it.
        var declared = new List<string>();
        foreach (var entityType in descriptor["EntityTypes"]!.AsArray())
        {
            foreach (var index in entityType!["Indexes"]!.AsArray())
            {
                declared.Add($"{entityType["Name"]!.GetValue<string>()}.{index!["Name"]!.GetValue<string>()} {index["Id"]!.GetValue<int>()}");
            }
        }

        var schema = LatticeSchema.Compile(json);

        // Every index has the identity the descriptor gives it, positive and unique in its
        // entity type.
        Assert.Equal(
            declared,
            schema.EntityTypes.SelectMany(entityType => entityType.Indexes, (entityType, index) => $"{entityType.Name}.{index.Name} {index.Id}"));
        Assert.All(schema.EntityTypes, entityType =>
        {
            Assert.All(entityType.Indexes, index => Assert.InRange(index.Id, 1, int.MaxValue));
            Assert.Distinct(entityType.Indexes.Select(index => index.Id));
        });

        // The classes are bound in this form too, and the stores accept the schema.
        Assert.True(schema.TryGetEntityType(typeof(IdentityUser), out _));
        Assert.True(schema.TryGetEntityType(typeof(IdentityRole), out _));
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
        AppSchema.ExpectInvalid(() => LatticeIdentitySchema.Validate<IdentityUser, IdentityRole>(schema), "Microsoft.AspNetCore.Identity.IdentityUser");
    }

    [Fact]
    public void Default_descriptor_has_the_same_fingerprints_whatever_classes_it_is_bound_to()
    {
        var standard = LatticeSchema.Compile(LatticeIdentitySchema.CreateDescriptor<IdentityUser, IdentityRole>());
        var application = LatticeSchema.Compile(LatticeIdentitySchema.CreateDescriptor<AppUser, AppRole>());

        // The .NET class decides nothing about how the data is stored, compared or kept unique.
        Assert.Equal(standard.Fingerprint, application.Fingerprint);
        Assert.Equal(
            standard.EntityTypes.Select(entityType => entityType.LayoutFingerprint),
            application.EntityTypes.Select(entityType => entityType.LayoutFingerprint));
    }
}
