using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Identity;
using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.AspNet.Identity;

/// <summary>
/// The part of a database schema the Identity stores keep their data in: the default
/// declaration, and the check that a schema supplied by the application has what the
/// stores need.
/// </summary>
/// <remarks>
/// <para>
/// <b>The application owns the schema.</b> A Lattice database has one schema, and the
/// application compiles it. This package does not add anything to it at run time. It
/// provides a default declaration of the Identity entity types, which an application uses
/// as it is, or takes as a file, changes and compiles together with its own entity types:
/// the file is <c>identity.schema.json</c> in the package sources, and
/// <see cref="CreateDescriptor{TUser, TRole}"/> returns the same text.
/// </para>
/// <para>
/// <b>What the stores need.</b> Eight entity types:
/// </para>
/// <list type="table">
/// <item><term>the user</term><description>The entity type bound to the application's user class, under any name. The fields of <see cref="IdentityUser{TKey}"/>, with its <c>Id</c> as the key and <c>ConcurrencyStamp</c> as the version; unique index <c>ByNormalizedUserName</c>, index <c>ByNormalizedEmail</c>.</description></item>
/// <item><term>the role</term><description>The entity type bound to the application's role class, under any name. The fields of <see cref="IdentityRole{TKey}"/>, with its <c>Id</c> as the key and <c>ConcurrencyStamp</c> as the version; unique index <c>ByNormalizedName</c>.</description></item>
/// <item><term>IdentityUserRole</term><description>One role of one user, with the key (<c>UserId</c>, <c>RoleId</c>). Indexes <c>ByUser</c> and <c>ByRole</c>.</description></item>
/// <item><term>IdentityUserClaim</term><description>One claim of one user, with a generated <c>Id</c> as the key. Indexes <c>ByUser</c> and <c>ByClaim</c>.</description></item>
/// <item><term>IdentityUserLogin</term><description>One external login, with the key (<c>LoginProvider</c>, <c>ProviderKey</c>). Index <c>ByUser</c>.</description></item>
/// <item><term>IdentityUserToken</term><description>One named value of a user: authentication tokens, the authenticator key, recovery codes. The key is (<c>UserId</c>, <c>LoginProvider</c>, <c>Name</c>). Index <c>ByUser</c>.</description></item>
/// <item><term>IdentityRoleClaim</term><description>One claim of one role, with a generated <c>Id</c> as the key. Index <c>ByRole</c>.</description></item>
/// <item><term>IdentityUserPasskey</term><description>One passkey of one user, with its credential id as the key, held as Base64Url text because a Binary field cannot be a key. The public key, the attestation object and the client data are Binary fields, the transports a nullable List of String. Index <c>ByUser</c>.</description></item>
/// </list>
/// <para>
/// The default declaration is the exact list of fields, keys and indexes. The database keeps
/// values unique, not the stores: user names and role names by a unique index; memberships,
/// external logins, tokens and passkeys by the primary key. The version lets it refuse a save or a
/// delete of a user or a role that has changed since it was read.
/// </para>
/// <para>
/// <b>What the application may change.</b> The classes of the user and the role, and the
/// names of their entity types. Fields for the properties a class adds: a settable property
/// without a field is refused by the database, unless it is marked
/// <see cref="Access.LatticeNotStoredAttribute"/>. More indexes, an index made unique, and entity
/// types of its own next to these. The string encoding of the schema, the string storage of a
/// field and the identities. A field added to an entity type other than the user and the role has
/// to be nullable, because the stores do not know it and leave it empty. Such an entity type may
/// also name a class, or an added field as its version; a field of the default declaration may
/// not be that version, because the database would replace the value the stores write.
/// <see cref="Validate{TUser, TRole}"/> says what has to stay as the default declares it.
/// </para>
/// </remarks>
public static class LatticeIdentitySchema
{
    private const string UserEntityName = "IdentityUser";
    private const string RoleEntityName = "IdentityRole";

    // The default declaration is also the statement of what the stores need: a schema is
    // valid when it contains everything declared here.
    private static readonly string DefaultDescriptor = ReadDefaultDescriptor();
    private static readonly LatticeSchema Default = LatticeSchema.Compile(DefaultDescriptor);
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    /// <summary>
    /// Returns the default JSON schema descriptor of the Identity data, with the user and
    /// the role entity types bound to the given classes.
    /// </summary>
    /// <remarks>
    /// Compile the result with <see cref="LatticeSchema.Compile"/> for a database that holds
    /// the Identity data and nothing else, with classes that add no stored properties. For
    /// anything more, save the text as the application's schema file and edit it: add the
    /// fields of the application's classes and the application's own entity types.
    /// </remarks>
    /// <typeparam name="TUser">The application's user class.</typeparam>
    /// <typeparam name="TRole">The application's role class.</typeparam>
    public static string CreateDescriptor<TUser, TRole>()
        where TUser : IdentityUser<string>
        where TRole : IdentityRole<string>
    {
        var descriptor = JsonNode.Parse(DefaultDescriptor)!;
        foreach (var table in descriptor["EntityTypes"]!.AsArray())
        {
            var name = table!["Name"]!.GetValue<string>();
            if (name == UserEntityName)
            {
                table["ClrType"] = typeof(TUser).FullName;
            }
            else if (name == RoleEntityName)
            {
                table["ClrType"] = typeof(TRole).FullName;
            }
        }

        return descriptor.ToJsonString(Indented);
    }

    /// <summary>
    /// Checks that a schema has everything the Identity stores need for the given user and
    /// role classes. The stores make the same check when they are created; an application
    /// calls it to learn about a mistake where it compiles its schema.
    /// </summary>
    /// <remarks>
    /// A schema that passes declares, for each entity type of the default declaration: the same
    /// primary key, with its fields in the same order; every field, with the same type,
    /// nullability and string comparison; every index, on the same fields, and unique where the
    /// default is. The element of a list is compared as a field is. The version of the user and of
    /// the role is <c>ConcurrencyStamp</c>. A field
    /// that the application added to another entity type is nullable, and only such a field is the
    /// version there. The check does not bind the classes: a property without a field is found by
    /// the database when the class is first used.
    /// </remarks>
    /// <typeparam name="TUser">The application's user class.</typeparam>
    /// <typeparam name="TRole">The application's role class.</typeparam>
    /// <param name="schema">The schema of the database that will hold the Identity data.</param>
    /// <exception cref="LatticeException">
    /// <see cref="LatticeErrorEnum.InvalidSchema"/>: the schema lacks an entity type, a
    /// field or an index, declares one, a primary key or a version differently, or adds a field
    /// that the stores could not fill. The message lists everything found.
    /// </exception>
    public static void Validate<TUser, TRole>(LatticeSchema schema)
        where TUser : IdentityUser<string>
        where TRole : IdentityRole<string> =>
        Validate(schema, typeof(TUser), typeof(TRole));

    internal static void Validate(LatticeSchema schema, Type userType, Type roleType)
    {
        ArgumentNullException.ThrowIfNull(schema);

        var problems = new List<string>();
        foreach (var required in Default.EntityTypes)
        {
            if (Find(schema, required, userType, roleType, problems) is { } actual)
            {
                Compare(required, actual, problems);
            }
        }

        if (problems.Count > 0)
        {
            throw new LatticeException(
                LatticeErrorEnum.InvalidSchema,
                $"The schema cannot hold the Identity data: {string.Join("; ", problems)}. Compare it with the default declaration, identity.schema.json.");
        }
    }

    // The user and the role are found by their classes, under whatever name the
    // application gave them; the other entity types by their names.
    private static LatticeEntityType? Find(LatticeSchema schema, LatticeEntityType required, Type userType, Type roleType, List<string> problems)
    {
        if (required.Name is UserEntityName or RoleEntityName)
        {
            var clrType = required.Name == UserEntityName ? userType : roleType;
            if (schema.TryGetEntityType(clrType, out var bound))
            {
                return bound;
            }

            problems.Add($"no entity type is declared for the class {clrType.FullName} (\"ClrType\")");
            return null;
        }

        if (schema.TryGetEntityType(required.Name, out var named))
        {
            return named;
        }

        problems.Add($"entity type '{required.Name}' is missing");
        return null;
    }

    private static void Compare(LatticeEntityType required, LatticeEntityType actual, List<string> problems)
    {
        var key = required.PrimaryKey.Select(field => field.Name);
        if (!actual.PrimaryKey.Select(field => field.Name).SequenceEqual(key))
        {
            problems.Add($"the primary key of '{actual.Name}' must be ({string.Join(", ", key)})");
        }

        if (required.Version is { } version && actual.Version?.Name != version.Name)
        {
            problems.Add($"the version of '{actual.Name}' must be '{version.Name}'");
        }

        // The database puts the version in place of the value of its field, a token for example.
        if (required.Version is null && actual.Version is { } added && required.TryGetField(added.Name, out _))
        {
            problems.Add($"the version of '{actual.Name}' must not be '{added.Name}', which the stores write");
        }

        CompareFields(required, actual, problems);
        CompareIndexes(required, actual, problems);
    }

    private static void CompareFields(LatticeEntityType required, LatticeEntityType actual, List<string> problems)
    {
        foreach (var field in required.Fields)
        {
            if (!actual.TryGetField(field.Name, out var found))
            {
                problems.Add($"field '{actual.Name}.{field.Name}' is missing");
            }
            else if (found.Declaration.Type != field.Declaration.Type || found.Declaration.IsNullable != field.Declaration.IsNullable)
            {
                var nullable = field.Declaration.IsNullable ? "nullable " : "";
                problems.Add($"field '{actual.Name}.{field.Name}' must be a {nullable}{field.Declaration.Type}");
            }
            else if (found.Declaration.Comparison != field.Declaration.Comparison)
            {
                problems.Add($"field '{actual.Name}.{field.Name}' must have the comparison {field.Declaration.Comparison}");
            }
            else if (field.Declaration.Element is { } element && !IsSame(element, found.Declaration.Element!))
            {
                var nullable = element.IsNullable ? "nullable " : "";
                problems.Add($"field '{actual.Name}.{field.Name}' must be a list of {nullable}{element.Type} with the comparison {element.Comparison}");
            }
        }

        // The application's own class fills the fields it adds to the user and the role. The
        // other entity types are written by the stores, which know the default fields only.
        if (required.ClrTypeName is not null)
        {
            return;
        }

        foreach (var added in actual.Fields.Where(field => !required.TryGetField(field.Name, out _)))
        {
            if (!added.Declaration.IsNullable)
            {
                problems.Add($"field '{actual.Name}.{added.Name}' must be nullable, because the stores do not fill it");
            }
        }
    }

    // An element of a list is compared as a field is.
    private static bool IsSame(LatticeValueDeclaration required, LatticeValueDeclaration actual) =>
        actual.Type == required.Type && actual.IsNullable == required.IsNullable && actual.Comparison == required.Comparison;

    private static void CompareIndexes(LatticeEntityType required, LatticeEntityType actual, List<string> problems)
    {
        foreach (var index in required.Indexes)
        {
            var fields = string.Join(", ", index.Parts.Select(part => part.Field.Name));
            if (!actual.TryGetIndex(index.Name, out var found))
            {
                problems.Add($"index '{actual.Name}.{index.Name}' on ({fields}) is missing");
            }
            else if (!found.Parts.Select(part => part.Field.Name).SequenceEqual(index.Parts.Select(part => part.Field.Name)))
            {
                problems.Add($"index '{actual.Name}.{index.Name}' must be on ({fields})");
            }
            else if (index.IsUnique && !found.IsUnique)
            {
                problems.Add($"index '{actual.Name}.{index.Name}' must be unique");
            }
        }
    }

    private static string ReadDefaultDescriptor()
    {
        using var stream = typeof(LatticeIdentitySchema).Assembly.GetManifestResourceStream("identity.schema.json")
            ?? throw new InvalidOperationException("The Identity schema descriptor is missing from the assembly.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
