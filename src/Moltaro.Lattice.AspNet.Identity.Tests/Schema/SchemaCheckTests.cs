using System.Text.Json.Nodes;

namespace Moltaro.Lattice.AspNet.Identity.Tests.Schema;

// The check of a schema the application edited: what it may choose, and what the stores rely on.
public sealed class SchemaCheckTests
{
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

        var exception = Assert.Throws<LatticeException>(() => LatticeIdentitySchema.Validate<AppUser, AppRole>(schema));

        Assert.Equal(LatticeErrorEnum.InvalidSchema, exception.Error);
        Assert.Contains("the primary key of 'IdentityUserRole' must be (UserId, RoleId)", exception.Message);
        Assert.Contains("the primary key of 'IdentityUserLogin' must be (LoginProvider, ProviderKey)", exception.Message);
        Assert.Contains("the version of 'User' must be 'ConcurrencyStamp'", exception.Message);
        Assert.Contains("the version of 'Role' must be 'ConcurrencyStamp'", exception.Message);
        Assert.Contains("the version of 'IdentityUserToken' must not be 'Value'", exception.Message);
        Assert.Contains("field 'IdentityUserClaim.ClaimType' must have the comparison Ordinal", exception.Message);
        Assert.Contains("field 'IdentityUserToken.CreatedAt' must be nullable", exception.Message);
        Assert.Contains("index 'IdentityRoleClaim.ByRole' on (RoleId) is missing", exception.Message);
    }

    [Fact]
    public void Schema_without_the_entity_type_of_passkeys_is_refused()
    {
        var schema = AppSchema.CompileWith(tables => tables.Remove(tables.Table("IdentityUserPasskey")));

        var exception = Assert.Throws<LatticeException>(() => LatticeIdentitySchema.Validate<AppUser, AppRole>(schema));

        Assert.Equal(LatticeErrorEnum.InvalidSchema, exception.Error);
        Assert.Contains("entity type 'IdentityUserPasskey' is missing", exception.Message);
    }

    // A schema that passes the check must not fail when the store writes the list.
    [Theory(Skip = LatticeSpecificationTests.PasskeysNotImplemented)]
    [InlineData("""{ "Type": "Int32" }""")]
    [InlineData("""{ "Type": "String", "Nullable": true }""")]
    [InlineData("""{ "Type": "String", "Comparison": "OrdinalIgnoreCase" }""")]
    public void List_whose_element_is_declared_otherwise_is_refused(string element)
    {
        var schema = AppSchema.CompileWith(tables =>
            tables.Table("IdentityUserPasskey").Named("Fields", "Transports")["Element"] = JsonNode.Parse(element));

        var exception = Assert.Throws<LatticeException>(() => LatticeIdentitySchema.Validate<AppUser, AppRole>(schema));

        Assert.Equal(LatticeErrorEnum.InvalidSchema, exception.Error);
        Assert.Contains("field 'IdentityUserPasskey.Transports'", exception.Message);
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

    private static JsonObject Field(int id, string name, string type, bool nullable) =>
        new() { ["Id"] = id, ["Name"] = name, ["Type"] = type, ["Nullable"] = nullable };
}
