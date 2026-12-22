using System.Buffers.Text;
using System.Security.Claims;
using Microsoft.AspNetCore.Identity;
using Moltaro.Lattice.Access;

namespace Moltaro.Lattice.AspNet.Identity;

// What a user or a role owns is stored as records. This is the one place that knows their entity
// types and fields, the classes Identity has for them, and the names of the indexes.
internal static class IdentityRecords
{
    public const string UserRole = "IdentityUserRole";
    public const string UserClaim = "IdentityUserClaim";
    public const string UserLogin = "IdentityUserLogin";
    public const string UserToken = "IdentityUserToken";
    public const string RoleClaim = "IdentityRoleClaim";
    public const string UserPasskey = "IdentityUserPasskey";

    // The field of a record that names its owner, and the index that finds the records of one owner.
    public const string UserId = "UserId";
    public const string RoleId = "RoleId";
    public const string ByUser = "ByUser";
    public const string ByRole = "ByRole";

    // The other indexes the stores search.
    public const string ByClaim = "ByClaim";
    public const string ByNormalizedUserName = "ByNormalizedUserName";
    public const string ByNormalizedEmail = "ByNormalizedEmail";
    public const string ByNormalizedName = "ByNormalizedName";

    private const string ClaimType = "ClaimType";
    private const string ClaimValue = "ClaimValue";
    private const string LoginProvider = "LoginProvider";
    private const string ProviderKey = "ProviderKey";
    private const string ProviderDisplayName = "ProviderDisplayName";
    private const string Name = "Name";
    private const string Value = "Value";
    private const string CredentialId = "CredentialId";
    private const string PublicKey = "PublicKey";
    private const string CreatedAt = "CreatedAt";
    private const string SignCount = "SignCount";
    private const string Transports = "Transports";
    private const string IsUserVerified = "IsUserVerified";
    private const string IsBackupEligible = "IsBackupEligible";
    private const string IsBackedUp = "IsBackedUp";
    private const string AttestationObject = "AttestationObject";
    private const string ClientDataJson = "ClientDataJson";

    // --- Keys ---

    // The key a record is stored under: a scalar, or a PrimaryKey of several fields.
    public static object KeyOf(LatticeRecord record)
    {
        var fields = record.EntityType.PrimaryKey;
        if (fields.Count == 1)
        {
            return record[fields[0].Name]!;
        }

        return PrimaryKey.Create([.. fields.Select(field => LatticeKeyPart.From(record[field.Name]!))]);
    }

    public static PrimaryKey UserRoleKey(string userId, string roleId) => PrimaryKey.Create(userId, roleId);

    public static PrimaryKey UserLoginKey(string loginProvider, string providerKey) => PrimaryKey.Create(loginProvider, providerKey);

    public static PrimaryKey UserTokenKey(string userId, string loginProvider, string name) => PrimaryKey.Create(userId, loginProvider, name);

    // A Binary field cannot be a key, so the credential id is kept as Base64Url text.
    public static string UserPasskeyKey(byte[] credentialId) => Base64Url.EncodeToString(credentialId);

    // --- New records ---

    public static LatticeRecord NewUserRole(ILatticeDatabase database, string userId, string roleId) =>
        new(database.Set(UserRole).EntityType)
        {
            [UserId] = userId,
            [RoleId] = roleId,
        };

    public static LatticeRecord NewUserClaim(ILatticeDatabase database, string userId, Claim claim) =>
        new(database.Set(UserClaim).EntityType)
        {
            ["Id"] = Guid.NewGuid(),
            [UserId] = userId,
            [ClaimType] = claim.Type,
            [ClaimValue] = claim.Value,
        };

    public static LatticeRecord NewUserLogin(ILatticeDatabase database, string userId, UserLoginInfo login) =>
        new(database.Set(UserLogin).EntityType)
        {
            [LoginProvider] = login.LoginProvider,
            [ProviderKey] = login.ProviderKey,
            [ProviderDisplayName] = login.ProviderDisplayName,
            [UserId] = userId,
        };

    public static LatticeRecord NewUserToken(ILatticeDatabase database, string userId, string loginProvider, string name) =>
        new(database.Set(UserToken).EntityType)
        {
            [UserId] = userId,
            [LoginProvider] = loginProvider,
            [Name] = name,
        };

    public static LatticeRecord NewRoleClaim(ILatticeDatabase database, string roleId, Claim claim) =>
        new(database.Set(RoleClaim).EntityType)
        {
            ["Id"] = Guid.NewGuid(),
            [RoleId] = roleId,
            [ClaimType] = claim.Type,
            [ClaimValue] = claim.Value,
        };

    public static LatticeRecord NewUserPasskey(ILatticeDatabase database, string userId, UserPasskeyInfo passkey)
    {
        var record = new LatticeRecord(database.Set(UserPasskey).EntityType)
        {
            [CredentialId] = UserPasskeyKey(passkey.CredentialId),
            [UserId] = userId,
            [PublicKey] = passkey.PublicKey,
            // In UTC, as the database keeps it, so that a kept passkey reads as a stored one.
            [CreatedAt] = passkey.CreatedAt.ToUniversalTime(),
            [Transports] = passkey.Transports,
            [IsBackupEligible] = passkey.IsBackupEligible,
            [AttestationObject] = passkey.AttestationObject,
            [ClientDataJson] = passkey.ClientDataJson,
        };
        UpdatePasskey(record, passkey);
        return record;
    }

    // --- Records and the classes of Identity ---

    public static IdentityUserLogin<string> ToUserLogin(LatticeRecord record) => new()
    {
        LoginProvider = record.Get<string>(LoginProvider)!,
        ProviderKey = record.Get<string>(ProviderKey)!,
        ProviderDisplayName = record.Get<string>(ProviderDisplayName),
        UserId = record.Get<string>(UserId)!,
    };

    public static UserLoginInfo ToLoginInfo(LatticeRecord record) => new(
        record.Get<string>(LoginProvider)!,
        record.Get<string>(ProviderKey)!,
        record.Get<string>(ProviderDisplayName));

    public static void SetLoginName(LatticeRecord record, string? displayName) => record[ProviderDisplayName] = displayName;

    public static IdentityUserToken<string> ToUserToken(LatticeRecord record) => new()
    {
        UserId = record.Get<string>(UserId)!,
        LoginProvider = record.Get<string>(LoginProvider)!,
        Name = record.Get<string>(Name)!,
        Value = record.Get<string>(Value),
    };

    public static void SetTokenValue(LatticeRecord record, string? value) => record[Value] = value;

    // The arrays are copied: a kept record returns its own, and the caller must not change it.
    public static UserPasskeyInfo ToPasskeyInfo(LatticeRecord record) => new(
        Base64Url.DecodeFromChars(record.Get<string>(CredentialId)!),
        [.. record.Get<byte[]>(PublicKey)!],
        record.Get<DateTimeOffset>(CreatedAt),
        record.Get<uint>(SignCount),
        record.Get<List<string>>(Transports)?.ToArray(),
        record.Get<bool>(IsUserVerified),
        record.Get<bool>(IsBackupEligible),
        record.Get<bool>(IsBackedUp),
        [.. record.Get<byte[]>(AttestationObject)!],
        [.. record.Get<byte[]>(ClientDataJson)!])
    {
        Name = record.Get<string>(Name),
    };

    // What an update of a passkey changes. The rest stays as it was created, as in the relational store.
    public static void UpdatePasskey(LatticeRecord record, UserPasskeyInfo passkey)
    {
        record[Name] = passkey.Name;
        record[SignCount] = passkey.SignCount;
        record[IsUserVerified] = passkey.IsUserVerified;
        record[IsBackedUp] = passkey.IsBackedUp;
    }

    // The claim of a user or of a role: both have the same two fields.
    public static Claim ToClaim(LatticeRecord record) =>
        new(record.Get<string>(ClaimType)!, record.Get<string>(ClaimValue)!);

    public static void SetClaim(LatticeRecord record, Claim claim)
    {
        record[ClaimType] = claim.Type;
        record[ClaimValue] = claim.Value;
    }

    public static bool HoldsClaim(LatticeRecord record, Claim claim) =>
        record.Get<string>(ClaimType) == claim.Type && record.Get<string>(ClaimValue) == claim.Value;
}
