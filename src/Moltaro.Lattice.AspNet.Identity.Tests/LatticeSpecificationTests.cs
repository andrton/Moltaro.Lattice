using System.Linq.Expressions;
using Microsoft.AspNetCore.Identity.Test;

namespace Moltaro.Lattice.AspNet.Identity.Tests;

// Microsoft's specification tests for an Identity store, run against the Lattice stores.
// The tests themselves are in the Specification folder, as published; this class only
// tells them how to get a store, a user and a role.
//
// The tests are inherited, so they cannot carry a Skip of their own: every one of them starts
// by asking for a test context, and that is where they are skipped. The stores are not
// implemented yet: remove that skip when they exist, and the tests have to pass.
public sealed class LatticeSpecificationTests : IdentitySpecificationTestBase<SpecificationUser, SpecificationRole>, IDisposable
{
    private const string PasskeysNotImplemented = "The Lattice Identity stores do not support passkeys yet: S02 of Epic 2.";

    private static readonly LatticeSchema Schema =
        LatticeSchema.Compile(LatticeIdentitySchema.CreateDescriptor<SpecificationUser, SpecificationRole>());

    private static readonly string[] PasskeyTests =
    [
        nameof(CanAddAndRetrievePasskey),
        nameof(CanRemovePasskey),
        nameof(CanAddMultiplePasskeys),
        nameof(UpdatingPasskeyChangesOnlyMutableFields),
    ];

    private readonly List<ILatticeDatabase> _databases = [];

    public void Dispose()
    {
        foreach (var database in _databases)
        {
            database.Dispose();
        }
    }

    // Not one of the published tests, but it needs their user class: two copies of one user that
    // compare as equal are still two objects, and a change belongs to one of them.
    [Fact]
    public async Task Change_belongs_to_one_of_two_copies_that_compare_as_equal()
    {
        var context = CreateTestContext();
        var users = CreateManager(context);
        var roles = CreateRoleManager(context);
        Assert.True((await roles.CreateAsync(new SpecificationRole("Auditor"))).Succeeded);
        Assert.True((await roles.CreateAsync(new SpecificationRole("Administrator"))).Succeeded);
        var user = CreateTestUser();
        Assert.True((await users.CreateAsync(user)).Succeeded);
        Assert.True((await users.AddToRoleAsync(user, "Auditor")).Succeeded);

        var first = (await users.FindByIdAsync(user.Id))!;
        var second = (await users.FindByIdAsync(user.Id))!;
        Assert.NotSame(first, second);
        Assert.Equal(first, second);

        // UserManager stops at the role the user has, after it has added the other one.
        Assert.False((await users.AddToRolesAsync(first, ["Administrator", "Auditor"])).Succeeded);

        Assert.True((await users.UpdateAsync(second)).Succeeded);
        Assert.Equal(["Auditor"], await users.GetRolesAsync(second));
    }

    // A test context is a database of its own, with the default declaration.
    protected override object CreateTestContext()
    {
        Assert.SkipWhen(PasskeyTests.Contains(TestContext.Current.TestMethod?.MethodName), PasskeysNotImplemented);
        Assert.Skip(SkipReason.StoresNotImplemented);

        var database = LatticeDatabase.Create(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            Schema = Schema,
        });
        database.OpenAsync().AsTask().GetAwaiter().GetResult();

        _databases.Add(database);
        return database;
    }

    protected override void AddUserStore(IServiceCollection services, object? context = null)
    {
        services.AddSingleton((ILatticeDatabase)context!);

        // Registers the user store and the role store together.
        new IdentityBuilder(typeof(SpecificationUser), typeof(SpecificationRole), services).AddLatticeStores();
    }

    protected override void AddRoleStore(IServiceCollection services, object? context = null)
    {
        // Registered together with the user store.
    }

    protected override void SetUserPasswordHash(SpecificationUser user, string hashedPassword) =>
        user.PasswordHash = hashedPassword;

    protected override SpecificationUser CreateTestUser(
        string namePrefix = "",
        string email = "",
        string phoneNumber = "",
        bool lockoutEnabled = false,
        DateTimeOffset? lockoutEnd = null,
        bool useNamePrefixAsUserName = false) =>
        new()
        {
            UserName = useNamePrefixAsUserName ? namePrefix : $"{namePrefix}{Guid.NewGuid()}",
            Email = email,
            PhoneNumber = phoneNumber,
            LockoutEnabled = lockoutEnabled,
            LockoutEnd = lockoutEnd,
        };

    protected override SpecificationRole CreateTestRole(string roleNamePrefix = "", bool useRoleNamePrefixAsRoleName = false) =>
        new(useRoleNamePrefixAsRoleName ? roleNamePrefix : $"{roleNamePrefix}{Guid.NewGuid()}");

    protected override Expression<Func<SpecificationUser, bool>> UserNameEqualsPredicate(string userName) =>
        user => user.UserName == userName;

    protected override Expression<Func<SpecificationUser, bool>> UserNameStartsWithPredicate(string userName) =>
        user => user.UserName!.StartsWith(userName);

    protected override Expression<Func<SpecificationRole, bool>> RoleNameEqualsPredicate(string roleName) =>
        role => role.Name == roleName;

    protected override Expression<Func<SpecificationRole, bool>> RoleNameStartsWithPredicate(string roleName) =>
        role => role.Name!.StartsWith(roleName);
}
