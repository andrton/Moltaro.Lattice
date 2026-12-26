# ASP.NET Core Identity

An ASP.NET Core application that signs its users in usually keeps them in a relational database
through Entity Framework. `Moltaro.Lattice.AspNet.Identity` keeps them in a Lattice database instead.
`UserManager`, `SignInManager` and `RoleManager` work as before, except for what
[one user, one copy](#one-user-one-copy) describes. Only the registration of the stores differs:
`AddLatticeStores()` where the application would call `AddEntityFrameworkStores`.

This page goes from an empty project to a signed-in user, then says what to change before real
users depend on it.

## From an empty project to a signed-in user

You need the .NET 10 SDK or a later one. Create a web application:

```bash
dotnet new web -o Accounts
cd Accounts
```

Then add two parts of Lattice: the stores, and the registration of the database in dependency
injection. No version of Lattice is published on nuget.org before its first release. Until then,
clone the Lattice repository next to your project and reference its two projects:

```bash
git clone https://github.com/andrton/Moltaro.Lattice.git ../Moltaro.Lattice
dotnet add reference ../Moltaro.Lattice/src/Moltaro.Lattice.AspNet.Identity
dotnet add reference ../Moltaro.Lattice/src/Moltaro.Lattice.DependencyInjection
```

After the first release, add the packages instead:

```bash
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

Start it with `dotnet run --urls http://localhost:5000`. In a second terminal with a bash-like
shell, such as Git Bash on Windows, register a user, sign in with a cookie and ask who you are:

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
- A save of a user writes it together with the roles, claims, logins, tokens and passkeys that
  were changed for it: all of it is stored, or nothing.
- Deleting a user deletes, in the same way, its role memberships, claims, logins, tokens and
  passkeys. Deleting a role deletes its claims and the memberships of its users.
- When a user joins a role while another request deletes that role, the membership can stay
  without its role. Identity no longer sees it, but a role created later with the same id would
  have that user. Identity gives every new role a new id, unless your code sets one.
- A user name is unique: when two requests register the same name at the same moment, one of them
  gets `DuplicateUserName`. The database keeps it unique, not a look before the save.
- A lookup by id, name, e-mail, login or passkey goes through a key or an index of the database.

For a database registered under a key, pass the key: `AddLatticeStores("identity")`.

### Your own sign-in pages

An application with sign-in pages of its own, such as Razor Pages, registers Identity without its
endpoints. `AddDefaultTokenProviders` gives the tokens of a password reset and of an e-mail
confirmation, and `AddIdentityCookies` the cookie that signs the user in. The stores are the same:

```csharp
builder.Services
    .AddIdentityCore<IdentityUser>()
    .AddRoles<IdentityRole>()
    .AddSignInManager()
    .AddDefaultTokenProviders()
    .AddLatticeStores();
builder.Services
    .AddAuthentication(IdentityConstants.ApplicationScheme)
    .AddIdentityCookies();
builder.Services.AddAuthorization();
```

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

The database that `AddLattice` opens is a master: the node of the database that executes its
writes. A master that keeps its data in PostgreSQL keeps the users across restarts. It needs two
changes: the schema in a file of your own, and a storage provider.

**The schema in a file.** With MemoryOnly the default declaration is enough as it is: the database
is new at every start, so it can take the declaration of whichever version of the package you use.
A store in PostgreSQL keeps the schema it was created with and refuses to open with another one
(`InvalidSchema`). A later version of the package may change its default declaration, so the store
needs the declaration it was created with, kept by you. Write the descriptor, the JSON text of the
declaration, to a file of your project once: put this line right after the `using` lines of
`Program.cs`, run the application once from the project folder, and remove the line.

```csharp
File.WriteAllText("identity.schema.json", LatticeIdentitySchema.CreateDescriptor<IdentityUser, IdentityRole>());
```

Then compile that file at every start, in place of the descriptor of the package. A web project
publishes the file with the application, as it does `appsettings.json`:

```csharp
var descriptor = File.ReadAllText(Path.Combine(builder.Environment.ContentRootPath, "identity.schema.json"));
var schema = LatticeSchema.Compile(descriptor);
LatticeIdentitySchema.Validate<IdentityUser, IdentityRole>(schema);
```

**The provider.** Add `Moltaro.Lattice.PostgreSql`: before the first release with
`dotnet add reference ../Moltaro.Lattice/src/Moltaro.Lattice.PostgreSql`, after it as a package.
Add `using Moltaro.Lattice.PostgreSql;`, put the connection string under `ConnectionStrings:Identity`
in the configuration, for example in `appsettings.json`, and give the master the provider in place
of `MemoryOnly`. The [hosting guide](hosting.md#keeping-data-in-postgresql) says what the server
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

Before you rely on it, know two limits:

- **The schema of a durable store cannot change yet.** A new property of your user class needs a
  new field, and the tool that migrates a store to a changed schema does not exist yet. Until it
  does, a user class that gains a stored property cannot be used with the store it had before.
  Decide the fields of your user class before the first real user.
- **`ProtectPersonalData` is not supported.** The stores do not encrypt personal data. With
  `options.Stores.ProtectPersonalData = true`, `UserManager` throws `InvalidOperationException` when
  it is created, so nothing is stored unprotected by mistake. With `MapIdentityApi` that is the
  first request that uses it: the application starts, and that request fails.

## Where the secrets travel

Password hashes, security stamps, authenticator keys and recovery codes are ordinary stored data. The
master holds them, its PostgreSQL store holds them, and every child, a read replica on another
server, holds a full copy in memory. Children load and follow the data over the replication port,
which a master opens when its `ListenUri` is set. That port has no authentication and no
encryption ([security of the replication port](replication.md#security-of-the-replication-port)).
Whoever reaches it can read every user, and can also write: set a new password hash or add a role,
and so take an account over.

Keep the Identity data in a database of its own whose master has no `ListenUri`, so that it opens
no port, or open the port only on a network that you trust as much as the database itself.

## Your own schema

`CreateDescriptor` returns the descriptor of the default declaration: eight entity types, for users,
roles, their claims, memberships, logins, tokens and passkeys. Use it as it is, or write it to a file
as [keeping the users](#keeping-the-users) shows and add your own fields and entity types there. Call
`LatticeIdentitySchema.Validate` right after you compile it: if the schema lacks or changes something
the stores need, it throws `LatticeException` with `InvalidSchema` and lists every difference.
Without that call the stores find the same mistake at the first request that uses them.

Each settable property that your user class adds needs a [field](schema.md#the-descriptor) or the
mark `[LatticeNotStored]`. `Validate` does not check this: the first use of the class fails with
`BindingFailed` and names the property. Your user and role classes keep a `string` key, as
`IdentityUser` and `IdentityRole` have: `AddLatticeStores` throws `InvalidOperationException` for
another key type.

## When a save fails

- `DuplicateUserName` in the `IdentityResult`: the name is taken. For e-mail addresses,
  `RequireUniqueEmail` alone can miss two registrations at the same moment: declare the index
  `ByNormalizedEmail` unique in your schema as well. Without a unique index two users can have one
  address, and `FindByEmailAsync` then throws `InvalidOperationException` instead of choosing one
  of them, because the caller may be about to reset a password.
- `LoginAlreadyAssociated`: the external login belongs to another user.
- `ConcurrencyFailure`: another request saved or deleted the same user first. Read the user again
  and repeat the change on the new copy. If the user is no longer there, it was deleted.
- A passkey whose credential id another user has is thrown as `LatticeException` with `DuplicateKey`,
  because Identity has no error for it. The passkey stays with that user.
- Any other failure that Identity has no error for is thrown as `LatticeException`.

**When you do not know whether the user was stored.** After `IndeterminateOutcome`, the save may have
happened. After `SynchronizationTimeout` on a child, the master stored it and the child has not
applied it yet: wait for `LatticeException.CommittedPosition` before you read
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
enumerated, whatever the filter: no index serves them. On an ARM64 machine with 16 cores, with one
caller and 100,000 users, `Users.Where(user => user.Email == email).ToList()` took about half a
second (a median of 513 ms) and allocated about 108 MB of managed memory for each call. On the same
machine a lookup through the store by id, by name or by login took 5 to 7 microseconds and allocated
1.0 to 1.5 KB.

So do not search users through `Users` in a request. Use the lookups of `UserManager`, which go
through the key and the indexes of the declaration: by id, name, e-mail, login or passkey. To search
by a field of your own, declare an index on it in [your own schema](#your-own-schema) and find the
users through that index ([finding by index](reading.md#finding-by-index)). Keep `Users` for
administration pages and tools.

`Users` and `Roles` are ordinary `IQueryable` sequences: use `ToList`, `Count` and `FirstOrDefault`.
The asynchronous operators of Entity Framework, such as `ToListAsync`, do not apply to them: with
Entity Framework referenced they compile, and throw when they run.

With a read limit set on the database (`ReadMemoryLimit` or `ReadTimeLimit`), a listing that goes
beyond it ends in `LatticeException` with `ReadLimitExceeded`. So can the delete of a user or a role
that owns very much, such as many thousands of claims, because the delete reads all of it first; such
a delete then deletes nothing.

## Several application servers

Each server of the application can hold a child of the Identity database, after you have read
[where the secrets travel](#where-the-secrets-travel). The master opens the replication port at its
`ListenUri`, here at every address of its machine that the host name resolves to. To open it on one
network alone, give the master's IP address there instead of the name
([where a master listens](hosting.md#where-a-master-listens)):

```csharp
builder.Services.AddLattice(new LatticeDatabaseOptions
{
    DatabaseName = "identity",
    PersistenceProvider = new LatticePostgreSqlProvider(
        builder.Configuration.GetConnectionString("Identity")!, "identity"),
    Schema = schema,
    ListenUri = new Uri("lattice://identity-master:7400"),
});
```

Each other server opens a child with the address of the master. Its schema comes from the master:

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
may not be found there. So carry the position of the database, the point its history of saves had
reached, from each response to the next request, and wait for it before Identity runs, as
[reading your own writes](reading.md#reading-your-own-writes) says. This middleware does it with a
cookie that Data Protection seals, so that a client cannot change it. Put it, with the two calls that
follow it, before `app.MapIdentityApi<IdentityUser>()`, put the function `TryUnseal` at the end of
`Program.cs`, and add `using Microsoft.AspNetCore.DataProtection;` and
`using System.Security.Cryptography;` at the top. Without the two calls, `WebApplication` runs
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
        // Refused: the cookie was changed, or sealed with keys this server does not have.
        if (!TryUnseal(protector, sealedPosition, out var position))
        {
            context.Response.Cookies.Delete(PositionCookie);
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        try
        {
            await database.WaitForPositionAsync(position, cancellationToken: context.RequestAborted);
        }
        catch (LatticeException exception) when (exception.Error == LatticeErrorEnum.SynchronizationTimeout)
        {
            // Not served: this server is behind. The cookie stays, so that a retry waits again.
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }
        catch (LatticeException exception) when (exception.Error == LatticeErrorEnum.HistoryMismatch)
        {
            // Not served: the database this server has does not hold that save, because the master was
            // replaced or its store lost the save. The cookie goes, so that a retry is served from what
            // this server has.
            context.Response.Cookies.Delete(PositionCookie);
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }
    }

    // Served: the response carries the position this server has when the response starts.
    context.Response.OnStarting(() =>
    {
        var cookie = new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Lax,
            Secure = context.Request.IsHttps,

            // Ends the cookie of a save that this server can never reach, so that it does not refuse the browser for good.
            MaxAge = TimeSpan.FromMinutes(10),
        };
        context.Response.Cookies.Append(PositionCookie, protector.Protect(database.Position.ToString()), cookie);
        return Task.CompletedTask;
    });

    await next(context);
});

// After the wait, so that the cookie of the user is checked against what this server has by then.
app.UseAuthentication();
app.UseAuthorization();
```

```csharp
// The position sealed in the cookie, or false when the cookie was changed or its keys are not here.
static bool TryUnseal(IDataProtector protector, string sealedPosition, out LatticePosition position)
{
    string? text;
    try
    {
        text = protector.Unprotect(sealedPosition);
    }
    catch (CryptographicException)
    {
        text = null;
    }

    return LatticePosition.TryParse(text, out position);
}
```

A request is served, or it is refused in one of three ways:

- **`400`, and the cookie is deleted.** The cookie was changed, or it was sealed with keys of Data
  Protection that this server does not have: the keys changed, or the servers do not share them. The
  browser sends its next request without the cookie, so the user is not locked out, but that request
  does not wait for the user's last save.
- **`503`, and the cookie stays.** This server has not reached the position within the
  `SynchronizationTimeout` of its child, 10 seconds by default. A retry waits again. If every
  retry fails, this server's child has usually lost its master (see "When a child loses its
  master" below). Rarely, PostgreSQL failed over and lost everything the master of
  that save wrote, and the child cannot tell such a save from one it has yet to receive. The
  `MaxAge` of the cookie bounds both: ten minutes after the last request that was served, the
  browser sends no cookie and is served again. That request does not wait for the user's last save,
  so a server whose child has lost its master then shows older data.
- **`503`, and the cookie is deleted.** The database this server has does not hold that save. A
  MemoryOnly master restarted, or PostgreSQL failed over to a standby that had not received the
  save. The next request is served from the database this server has. That is the current one when
  the cookie was the older. It is the old one when a MemoryOnly master restarted and this server's
  child still holds the data from before, until that server is restarted (see "When a child loses its
  master" below).

The servers must share the keys of Data Protection, as they already must for the cookies of Identity.

When the browser sends two requests at once, the response that arrives last sets the cookie, and it
may carry the older position. The next request then waits only for that one and may not see what the
other request saved. A page whose next step depends on its save should not send other requests at
the same time.

**When a child loses its master.** The child connects again by itself
([when a child falls behind or disconnects](replication.md#when-a-child-falls-behind-or-disconnects)).
Until it is back it still answers reads, but registrations and every other save on that server fail,
and a request whose cookie carries a position the child has not reached waits for the
`SynchronizationTimeout` and then gets `503`; the cookie stays.

After a longer outage or a restart of the master the child can report `ReloadRequired` in
`GetLocalStatus()`. It then keeps serving old data until you restart the process of that server,
which opens a new child with the current data. If the master was MemoryOnly, a request that carries a
save made since its restart gets `503` and its cookie is deleted. The next request is served from the
old data.

The [Identity sample](../../src/Moltaro.Lattice.Samples/Hosting/IdentitySample.cs) registers a user,
checks a password, and adds a role, an external login and a passkey.
