using System.Text.Json.Nodes;
using Moltaro.Lattice.Access;

namespace Moltaro.Lattice.AspNet.Identity.Tests.Schema;

// The check of a schema the application supplies: what it may choose, and what the stores rely on.
public sealed class SchemaCheckTests
{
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
    public void Application_chooses_identities_and_string_storage_and_adds_fields()
    {
        var schema = AppSchema.CompileWith(tables =>
        {
            tables.Table("IdentityUserRole")["Id"] = 30;
            tables.Table("IdentityUserClaim").Named("Indexes", "ByUser")["Id"] = 20;
            tables.Table("IdentityUserClaim").Named("Fields", "ClaimType")["StringStorage"] = "Dictionary";

            // The stores leave this one empty. The application's class fills the other.
            tables.Table("IdentityUserToken")["Fields"]!.AsArray().Add(Field(5, "CreatedAt", "DateTimeOffset", nullable: true));
            tables.Table("User")["Fields"]!.AsArray().Add(Field(18, "SignInCount", "Int32", nullable: false));

            // The database fills this one.
            tables.Table("IdentityUserLogin")["Fields"]!.AsArray().Add(Field(5, "Stamp", "String", nullable: true));
            tables.Table("IdentityUserLogin")["Version"] = "Stamp";
        });

        LatticeIdentitySchema.Validate<AppUser, AppRole>(schema);
    }

    [Fact]
    public void Application_may_make_the_schema_stricter()
    {
        // For example one account per email address.
        var schema = AppSchema.CompileWith(tables => tables.Table("User").Named("Indexes", "ByNormalizedEmail")["Unique"] = true);

        LatticeIdentitySchema.Validate<AppUser, AppRole>(schema);
    }

    [Fact]
    public void Schema_that_lacks_what_the_stores_need_is_refused_with_a_list()
    {
        // An entity type is gone.
        AppSchema.ExpectInvalid(
            () => Validate(tables => tables.Remove(tables.Table("IdentityUserToken"))),
            "entity type 'IdentityUserToken' is missing");

        // A field is gone, or is declared differently.
        AppSchema.ExpectInvalid(
            () => Validate(tables => tables.Table("User")["Fields"]!.AsArray().Remove(tables.Table("User").Named("Fields", "PhoneNumber"))),
            "field 'User.PhoneNumber' is missing");
        AppSchema.ExpectInvalid(
            () => Validate(tables => tables.Table("IdentityUserClaim").Named("Fields", "ClaimValue")["Type"] = "Int32"),
            "field 'IdentityUserClaim.ClaimValue' must be a nullable String");

        // An index is gone, covers other fields, or no longer keeps values unique.
        AppSchema.ExpectInvalid(
            () => Validate(tables => tables.Table("IdentityUserClaim")["Indexes"]!.AsArray().Remove(tables.Table("IdentityUserClaim").Named("Indexes", "ByClaim"))),
            "index 'IdentityUserClaim.ByClaim' on (ClaimType, ClaimValue) is missing");
        AppSchema.ExpectInvalid(
            () => Validate(tables => tables.Table("IdentityUserClaim").Named("Indexes", "ByClaim")["Fields"] = new JsonArray(4, 3)),
            "index 'IdentityUserClaim.ByClaim' must be on (ClaimType, ClaimValue)");
        AppSchema.ExpectInvalid(
            () => Validate(tables => tables.Table("User").Named("Indexes", "ByNormalizedUserName")["Unique"] = false),
            "index 'User.ByNormalizedUserName' must be unique");

        // Everything found is reported at once.
        var exception = AppSchema.ExpectInvalid(
            () => Validate(tables =>
            {
                tables.Remove(tables.Table("IdentityRoleClaim"));
                tables.Table("Role").Named("Indexes", "ByNormalizedName")["Unique"] = false;
            }),
            "entity type 'IdentityRoleClaim' is missing");
        Assert.Contains("index 'Role.ByNormalizedName' must be unique", exception.Message);
    }

    [Fact]
    public void Schema_without_the_entity_type_of_passkeys_is_refused()
    {
        var schema = AppSchema.CompileWith(tables => tables.Remove(tables.Table("IdentityUserPasskey")));

        AppSchema.ExpectInvalid(() => LatticeIdentitySchema.Validate<AppUser, AppRole>(schema), "entity type 'IdentityUserPasskey' is missing");
    }

    [Fact]
    public void Every_difference_the_stores_cannot_work_with_is_named_in_one_message()
    {
        var schema = AppSchema.CompileWith(tables =>
        {
            // The key fields in another order, and one of them missing.
            tables.Table("IdentityUserRole")["PrimaryKey"] = new JsonArray(2, 1);
            tables.Table("IdentityUserLogin")["PrimaryKey"] = new JsonArray(1);

            // No version, another field as the version, and a version in place of a stored value.
            tables.Table("User").AsObject().Remove("Version");
            tables.Table("Role")["Version"] = "Name";
            tables.Table("IdentityUserToken")["Version"] = "Value";

            tables.Table("IdentityUserClaim").Named("Fields", "ClaimType")["Comparison"] = "OrdinalIgnoreCase";
            tables.Table("IdentityUserToken")["Fields"]!.AsArray().Add(Field(5, "CreatedAt", "DateTimeOffset", nullable: false));

            // Something the check has always refused.
            tables.Table("IdentityRoleClaim")["Indexes"] = new JsonArray();
        });

        var exception = AppSchema.ExpectInvalid(
            () => LatticeIdentitySchema.Validate<AppUser, AppRole>(schema),
            "the primary key of 'IdentityUserRole' must be (UserId, RoleId)");

        Assert.Contains("the primary key of 'IdentityUserLogin' must be (LoginProvider, ProviderKey)", exception.Message);
        Assert.Contains("the version of 'User' must be 'ConcurrencyStamp'", exception.Message);
        Assert.Contains("the version of 'Role' must be 'ConcurrencyStamp'", exception.Message);
        Assert.Contains("the version of 'IdentityUserToken' must not be 'Value'", exception.Message);
        Assert.Contains("field 'IdentityUserClaim.ClaimType' must have the comparison Ordinal", exception.Message);
        Assert.Contains("field 'IdentityUserToken.CreatedAt' must be nullable", exception.Message);
        Assert.Contains("index 'IdentityRoleClaim.ByRole' on (RoleId) is missing", exception.Message);
    }

    // The element of a list is compared as a field is: its type, its nullability and its string comparison.
    [Theory]
    [InlineData("""{ "Type": "Int32" }""")]
    [InlineData("""{ "Type": "String", "Nullable": true }""")]
    [InlineData("""{ "Type": "String", "Comparison": "OrdinalIgnoreCase" }""")]
    public void List_whose_element_is_declared_otherwise_is_refused(string element)
    {
        var schema = AppSchema.CompileWith(tables =>
            tables.Table("IdentityUserPasskey").Named("Fields", "Transports")["Element"] = JsonNode.Parse(element));

        AppSchema.ExpectInvalid(() => LatticeIdentitySchema.Validate<AppUser, AppRole>(schema), "field 'IdentityUserPasskey.Transports'");
    }

    [Fact]
    public void Identity_requires_the_entire_key_to_be_the_Id_field()
    {
        var schema = AppSchema.CompileWith(tables => tables.Table("User")["PrimaryKey"] = new JsonArray(1, 15));

        AppSchema.ExpectInvalid(() => LatticeIdentitySchema.Validate<AppUser, AppRole>(schema), "primary key of 'User'");
    }

    private static void Validate(Action<JsonArray> mistake) =>
        LatticeIdentitySchema.Validate<AppUser, AppRole>(AppSchema.CompileWith(mistake));

    private static JsonObject Field(int id, string name, string type, bool nullable) =>
        new() { ["Id"] = id, ["Name"] = name, ["Type"] = type, ["Nullable"] = nullable };
}
