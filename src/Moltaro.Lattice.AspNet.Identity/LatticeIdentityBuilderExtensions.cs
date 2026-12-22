using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;

namespace Moltaro.Lattice.AspNet.Identity;

/// <summary>
/// Makes ASP.NET Core Identity keep its users and roles in a Lattice database.
/// </summary>
public static class LatticeIdentityBuilderExtensions
{
    /// <summary>
    /// Registers the Lattice stores for the user class, and for the role class when roles
    /// were added. Call it where an application would otherwise register the Entity
    /// Framework stores; <c>UserManager</c>, <c>SignInManager</c> and <c>RoleManager</c>
    /// work as before.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The stores take <see cref="ILatticeDatabase"/> from the container: the default
    /// database, or the one registered under <paramref name="key"/>.
    /// </para>
    /// <para>
    /// The schema of that database belongs to the application. It has to contain the entity
    /// types, fields, primary keys, versions and indexes described by
    /// <see cref="LatticeIdentitySchema"/>, which also provides a default declaration to start
    /// from. The schema is checked when a store is created, with the database open; one the
    /// stores cannot use is refused with <see cref="LatticeErrorEnum.InvalidSchema"/> and a list
    /// of what is missing or different. <see cref="LatticeIdentitySchema.Validate{TUser, TRole}"/>
    /// makes the same check earlier.
    /// </para>
    /// <para>
    /// The user class derives from <see cref="IdentityUser{TKey}"/> and the role class from
    /// <see cref="IdentityRole{TKey}"/>, both with a <see cref="string"/> key. They may be the
    /// application's own classes with properties of their own.
    /// </para>
    /// <para>
    /// A role, a claim, an external login, a token or a passkey is written together with its user, and
    /// a claim of a role with its role, in one batch: all of it is stored or nothing. An outdated copy
    /// is refused as Identity's concurrency failure. A failure that Identity has no error for reaches
    /// the caller as a <see cref="LatticeException"/>, for example
    /// <see cref="LatticeErrorEnum.IndeterminateOutcome"/>.
    /// </para>
    /// <para>
    /// A passkey belongs to one user. Adding a passkey whose credential id another user has leaves it
    /// with that user, and the save reaches the caller as a <see cref="LatticeException"/> with
    /// <see cref="LatticeErrorEnum.DuplicateKey"/>, because Identity has no error for it.
    /// </para>
    /// </remarks>
    /// <param name="builder">The Identity builder.</param>
    /// <param name="key">
    /// The key the database was registered under in the application, as the keyed
    /// <c>AddLattice</c> of the dependency injection package takes it; <see langword="null"/>
    /// for the default database. It is often the <see cref="LatticeDatabaseOptions.DatabaseName"/>
    /// of the database, but need not be.
    /// </param>
    /// <exception cref="InvalidOperationException">
    /// The user or the role class does not have a <see cref="string"/> key.
    /// </exception>
    public static IdentityBuilder AddLatticeStores(this IdentityBuilder builder, string? key = null)
    {
        ArgumentNullException.ThrowIfNull(builder);

        var userType = builder.UserType;
        var roleType = builder.RoleType ?? typeof(IdentityRole);
        RequireStringKey(userType, typeof(IdentityUser<string>));
        RequireStringKey(roleType, typeof(IdentityRole<string>));

        var createUserStore = ActivatorUtilities.CreateFactory(
            typeof(LatticeUserStore<,>).MakeGenericType(userType, roleType),
            [typeof(ILatticeDatabase)]);
        builder.Services.AddScoped(
            typeof(IUserStore<>).MakeGenericType(userType),
            provider => createUserStore(provider, [ResolveDatabase(provider, key, userType, roleType)]));

        if (builder.RoleType is not null)
        {
            var createRoleStore = ActivatorUtilities.CreateFactory(
                typeof(LatticeRoleStore<>).MakeGenericType(roleType),
                [typeof(ILatticeDatabase)]);
            builder.Services.AddScoped(
                typeof(IRoleStore<>).MakeGenericType(roleType),
                provider => createRoleStore(provider, [ResolveDatabase(provider, key, userType, roleType)]));
        }

        return builder;
    }

    // The schema comes from the application, and on a child from its master, so it is
    // checked against the database a store is about to use, not at registration.
    private static ILatticeDatabase ResolveDatabase(IServiceProvider provider, string? key, Type userType, Type roleType)
    {
        var database = key is null
            ? provider.GetRequiredService<ILatticeDatabase>()
            : provider.GetRequiredKeyedService<ILatticeDatabase>(key);

        LatticeIdentitySchema.Validate(database.Schema, userType, roleType);
        return database;
    }

    private static void RequireStringKey(Type type, Type requiredBase)
    {
        if (!requiredBase.IsAssignableFrom(type))
        {
            throw new InvalidOperationException($"{type.Name} must derive from {requiredBase.Name[..^2]}<string>: the Lattice stores support string keys.");
        }
    }
}
