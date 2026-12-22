# ASP.NET Core Identity

An ASP.NET Core application that signs its users in usually keeps them in a relational database
through Entity Framework. `Moltaro.Lattice.AspNet.Identity` keeps them in a Lattice database instead.
`UserManager`, `SignInManager` and `RoleManager` work as before; only the registration of the stores
differs: `AddLatticeStores()` where the application would call `AddEntityFrameworkStores`.

This page goes from an empty project to a signed-in user, then says what to change before real
users depend on it.

## From an empty project to a signed-in user

You need the .NET 10 SDK or a later one. Create a web application and add two packages: the stores,
and the registration of the database in dependency injection.

```bash
dotnet new web -o Accounts
cd Accounts
dotnet add package Moltaro.Lattice.AspNet.Identity --prerelease
dotnet add package Moltaro.Lattice.DependencyInjection --prerelease
```

Replace `Program.cs` with this:

```csharp
using System.Security.Claims;
using Microsoft.AspNetCore.Identity;
using Moltaro.Lattice;
using Moltaro.Lattice.AspNet.Identity;
using Moltaro.Lattice.DependencyInjection;
using Moltaro.Lattice.Schema;

var builder = WebApplication.CreateBuilder(args);

// The schema of the database: the default declaration of the Identity data, checked at once.
var schema = LatticeSchema.Compile(LatticeIdentitySchema.CreateDescriptor<IdentityUser, IdentityRole>());
LatticeIdentitySchema.Validate<IdentityUser, IdentityRole>(schema);

// The database opens when the application starts. MemoryOnly keeps the users in memory only.
builder.Services.AddLattice(new LatticeDatabaseOptions
{
    DatabaseName = "identity",
    PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
    Schema = schema,
});

// Identity with its endpoints for registering and signing in, and the Lattice stores.
builder.Services
    .AddIdentityApiEndpoints<IdentityUser>()
    .AddRoles<IdentityRole>()
    .AddLatticeStores();
builder.Services.AddAuthorization();

var app = builder.Build();

app.MapIdentityApi<IdentityUser>();
app.MapGet("/me", (ClaimsPrincipal user) => $"Signed in as {user.Identity!.Name}").RequireAuthorization();

app.Run();
```

Start it with `dotnet run` and note the address it prints, such as `http://localhost:5000`. In a
second terminal, register a user, sign in with a cookie and ask who you are:

```bash
curl -i http://localhost:5000/register -H "Content-Type: application/json" \
  -d '{"email":"ada@example.org","password":"Correct-Horse-9"}'
curl -i "http://localhost:5000/login?useCookies=true" -c cookies.txt -H "Content-Type: application/json" \
  -d '{"email":"ada@example.org","password":"Correct-Horse-9"}'
curl http://localhost:5000/me -b cookies.txt
```

The first two answer `200 OK` and the last one `Signed in as ada@example.org`. Registering the same
address again answers `400` with the error `DuplicateUserName`.

**If it does not start.** `LatticeException` with `InvalidSchema` lists what the schema lacks for the
stores ([your own schema](#your-own-schema)). With `InvalidConfiguration`, an option of the database
breaks its rule, and the message names it.

### What the default does

- The users and roles live in memory and are gone when the application stops. To keep them, see
  [keeping the users](#keeping-the-users).
- A user is saved together with its roles, claims, logins, tokens and passkeys: all of it is
  stored, or nothing.
- A user name is unique: when two requests register the same name at the same moment, one of them
  gets `DuplicateUserName`. The database keeps it unique, not a look before the save.
- A lookup by id, name, e-mail, login or passkey goes through a key or an index of the database.

For a database registered under a key, pass the key: `AddLatticeStores("identity")`. An application
that registers its own sign-in pages uses `AddIdentityCore<IdentityUser>()`, `AddSignInManager()` and
the cookies of `AddIdentityCookies()` in place of `AddIdentityApiEndpoints`; the stores are the same.

### Creating the first roles

The database opens when the application starts. To create roles at startup, start the
application, create them, and then wait for its end in place of `app.Run()`:

```csharp
await app.StartAsync();
await using (var scope = app.Services.CreateAsyncScope())
{
    var roles = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole>>();
    await roles.CreateAsync(new IdentityRole("Administrator"));
}

await app.WaitForShutdownAsync();
```

## Keeping the users

A master that keeps its data in PostgreSQL keeps the users across restarts. Add the package
`Moltaro.Lattice.PostgreSql` and `using Moltaro.Lattice.PostgreSql;`, and give the master a provider in
place of `MemoryOnly`. The [hosting guide](hosting.md#keeping-data-in-postgresql) says what the server
needs and what each open error means.

```csharp
builder.Services.AddLattice(new LatticeDatabaseOptions
{
    DatabaseName = "identity",
    PersistenceProvider = new LatticePostgreSqlProvider(
        builder.Configuration.GetConnectionString("Identity")!, "identity"),
    Schema = schema,
});
```

Before you rely on it, know three limits:

- **The schema of a durable store cannot change yet.** A new property of your user class needs a
  new field, and the tool that migrates a store to a changed schema does not exist yet. Until it
  does, a user class that gains a stored property cannot be used with the store it had before. Decide the
  fields of your user class before the first real user.
- **Keep your schema in a file.** The store opens only with the schema it was created with, and
  refuses another one with `InvalidSchema`. Save the text of `CreateDescriptor` as your schema file
  once and compile that file, so that a later version of the package cannot change the schema under
  the store.
- **`ProtectPersonalData` is not supported.** The stores do not encrypt personal data. With
  `options.Stores.ProtectPersonalData = true`, `UserManager` throws `InvalidOperationException` when
  it is created, so nothing is stored unprotected by mistake.

## Where the secrets travel

Password hashes, security stamps, authenticator keys and recovery codes are ordinary stored data. The
master holds them, its PostgreSQL store holds them, and every child holds a full copy in memory. A
child loads and follows them over the
[replication port](replication.md#security-of-the-replication-port), which has no authentication and
no encryption: whoever reaches that port can read every user.

Keep the Identity data on a master alone, in a database of its own, or run children only on a network
that you trust as much as the database itself.

## Your own schema

`CreateDescriptor` returns a default declaration: eight entity types, for users, roles, their claims,
memberships, logins, tokens and passkeys. Use it as it is, or save it as your schema file and add
your own fields and entity types. Then call `LatticeIdentitySchema.Validate` right after you compile
it: if the schema lacks or changes something the stores need, it throws `LatticeException` with
`InvalidSchema` and lists every difference. Without that call the stores find the same mistake at
the first request that uses them.

Each settable property that your user class adds needs a [field](schema.md#the-descriptor) or the
mark `[LatticeNotStored]`. `Validate` does not check this: the first use of the class fails with
`BindingFailed` and names the property.

## When a save fails

- `DuplicateUserName` in the `IdentityResult`: the name is taken. For e-mail addresses,
  `RequireUniqueEmail` alone can miss two registrations at the same moment: declare the index
  `ByNormalizedEmail` unique in your schema as well.
- `LoginAlreadyAssociated`: the external login belongs to another user.
- `ConcurrencyFailure`: another request saved or deleted the same user first. Read the user again
  and repeat the change on the new copy. If the user is no longer there, it was deleted.
- A passkey whose credential id another user has is thrown as `LatticeException` with `DuplicateKey`,
  because Identity has no error for it. The passkey stays with that user.
- Any other failure that Identity has no error for is thrown as `LatticeException`.

**When you do not know whether the user was stored.** After `IndeterminateOutcome`, the save may have
happened. After `SynchronizationTimeout` on a child, the master stored it and the child has not
applied it yet: wait for its `CommittedPosition` before you read
([writes through a child](writes-and-outcomes.md#writes-through-a-child)). In both cases look the user
up, for example with `FindByNameAsync`, before you register it again.

## One user, one copy

A read returns a copy. Entity Framework gives one request one tracked object per user; here every
read gives a new object. Some code you are used to behaves differently.

- **Two copies of one user in one request.** If a request reads the same user twice, for example with
  `FindByIdAsync` and with `GetUserAsync(User)`, and changes and saves both, the second save is a
  `ConcurrencyFailure`. Read the user once per request and pass that object on.
- **A change that never reached `UpdateAsync`.** `UserManager` tells the store of a change, such as a
  new role, before it saves the user. When it reports a failure without saving, because a validator
  refused the user or `AddToRolesAsync` met a role the user already has, the store keeps the change
  for that object, and the next successful save of the same object writes it. The relational stores
  behave the same way. To drop such a change, read the user again and go on with the new copy.
- **Copying the version.** `ConcurrencyStamp` is the version of the user. If you put the current
  `ConcurrencyStamp` into an older copy, you ask for that copy to win: its save overwrites what
  another request saved. If a change is kept for that copy, as above, the save is a
  `ConcurrencyFailure` anyway, because the change was made at the older version. Read the user again.

## Listing users and roles

`UserManager.Users` and `RoleManager.Roles` read every user or every role, each time they are
enumerated, whatever the filter: no index serves them. On a rented ARM64 machine with 16 cores, with one
caller and 100,000 users, `Users.Where(user => user.Email == email).ToList()` took about half a second
(a median of 513 ms) and allocated about 108 MB of managed memory for each call. On the same machine a
lookup through the store by id, by name or by login took 5 to 7 microseconds and allocated 1.0 to 1.5 KB.

So do not search users through `Users` in a request. Use the lookups of `UserManager`, which go through
the key and the indexes of the declaration: by id, name, e-mail, login or passkey. To search by a field of your own,
declare an index on it in [your own schema](#your-own-schema) and find the users through that index
([finding by index](reading.md#finding-by-index)). Keep `Users` for administration pages and tools.

`Users` and `Roles` are ordinary `IQueryable` sequences: use `ToList`, `Count` and `FirstOrDefault`. The
asynchronous operators of Entity Framework, such as `ToListAsync`, do not apply to them.

With a read limit set on the database (`ReadMemoryLimit` or `ReadTimeLimit`), a listing that goes
beyond it ends in `LatticeException` with `ReadLimitExceeded`. So can the delete of a user or a role
that owns very much, such as many thousands of claims, because the delete reads all of it first; such
a delete then deletes nothing.

## Several application servers

Each server of the application can hold a child of the Identity database, after you have read
[where the secrets travel](#where-the-secrets-travel). The master listens at its `ListenUri`
([master and children](replication.md)). A child registers like the master, with its role and the
address of the master; its schema comes from the master:

```csharp
builder.Services.AddLattice(new LatticeDatabaseOptions
{
    DatabaseName = "identity",
    Role = LatticeRoleEnum.Child,
    PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
    MasterUri = new Uri("lattice://identity-master:7400"),
});
```

A save through a child is executed by the master and returns when that child has it. Another child
may not have it yet: a user who registers on one server and signs in on the next request at another
may not be found there. So carry the position of the database from each response to the next
request, and wait for it before Identity runs, as
[reading your own writes](reading.md#reading-your-own-writes) says. This middleware does it with a
cookie that Data Protection seals, so that a client cannot change it. Put it, with the two calls that
follow it, before `app.MapIdentityApi<IdentityUser>()`, and add `using Microsoft.AspNetCore.DataProtection;`
and `using System.Security.Cryptography;` at the top. Without the two calls, `WebApplication` runs
authentication before the middleware, and the check of the sign-in cookie can read the user before
this server has waited for it:

```csharp
const string PositionCookie = "lattice-position";

app.Use(async (context, next) =>
{
    var database = context.RequestServices.GetRequiredService<ILatticeDatabase>();
    var protector = context.RequestServices.GetRequiredService<IDataProtectionProvider>().CreateProtector(PositionCookie);

    if (context.Request.Cookies.TryGetValue(PositionCookie, out var sealedPosition))
    {
        string? text = null;
        try
        {
            text = protector.Unprotect(sealedPosition);
        }
        catch (CryptographicException)
        {
        }

        // A position that was changed or is not one is refused, not ignored.
        if (!LatticePosition.TryParse(text, out var position))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        try
        {
            await database.WaitForPositionAsync(position, cancellationToken: context.RequestAborted);
        }
        catch (LatticeException exception) when (exception.Error == LatticeErrorEnum.SynchronizationTimeout)
        {
            // This server is behind: the client may try again.
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }
        catch (LatticeException exception) when (exception.Error == LatticeErrorEnum.HistoryMismatch)
        {
            // The database was replaced since that position, and what was written then is not in it.
        }
    }

    context.Response.OnStarting(() =>
    {
        var cookie = new CookieOptions { HttpOnly = true, SameSite = SameSiteMode.Lax, Secure = context.Request.IsHttps };
        context.Response.Cookies.Append(PositionCookie, protector.Protect(database.Position.ToString()), cookie);
        return Task.CompletedTask;
    });

    await next(context);
});

// After the wait, so that the cookie of the user is checked against what this server has by then.
app.UseAuthentication();
app.UseAuthorization();
```

The servers must share the keys of Data Protection, as they already must for the cookies of Identity.
The wait is bounded by the `SynchronizationTimeout` of the child, 10 seconds by default.

When the browser sends two requests at once, the response that arrives last sets the cookie, and it
may carry the older position. The next request then waits only for that one and may not see what the
other request saved. A page whose next step depends on its save should not send other requests at
the same time.

The [Identity sample](../../src/Moltaro.Lattice.Samples/Hosting/IdentitySample.cs) registers a user,
checks a password, and adds a role, an external login and a passkey.
