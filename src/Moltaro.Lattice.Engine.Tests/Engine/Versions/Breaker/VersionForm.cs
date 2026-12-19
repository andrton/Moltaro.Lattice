using Moltaro.Lattice.Access;
using static Moltaro.Lattice.Engine.Tests.Engine.Versions.Breaker.VersionedSchema;

namespace Moltaro.Lattice.Engine.Tests.Engine.Versions.Breaker;

// One versioned entity type in one form of access: Account (an Int64 version) or Member (a String version),
// through its class or by name. An entity is an Account, a Member or a LatticeRecord, as the form reads it;
// its version is read back as an object, so that the probes compare the forms alike.
internal sealed record VersionForm(bool Int64Version, bool ByClass)
{
    public static IEnumerable<TheoryDataRow<bool, bool>> All =>
    [
        new(true, true),
        new(true, false),
        new(false, true),
        new(false, false),
    ];

    public string EntityType => Int64Version ? "Account" : "Member";

    public object New(ILatticeDatabase database, int number, string name)
    {
        if (ByClass)
        {
            return Int64Version ? new Account { Id = number, Name = name } : new Member { Id = $"m{number}", Name = name };
        }

        return Int64Version
            ? AccountRecord(database.Set(EntityType), number, name)
            : MemberRecord(database.Set(EntityType), $"m{number}", name);
    }

    public object? Read(ILatticeDatabase database, int number)
    {
        if (!ByClass)
        {
            return Int64Version ? database.Set(EntityType).Get((long)number) : database.Set(EntityType).Get($"m{number}");
        }

        return Int64Version ? database.Set<Account>().Get((long)number) : database.Set<Member>().Get($"m{number}");
    }

    // A new object that holds the same inputs as the entity, its version included, as an application rebuilds
    // them to repeat a write.
    public object Copy(ILatticeDatabase database, object entity, int number)
    {
        var copy = New(database, number, NameOf(entity));
        SetVersion(copy, VersionOf(entity));
        return copy;
    }

    // A version the database never assigned to the entity: another value of the field's type.
    public object? OtherVersion(object? version) => Int64Version ? (long)version! + 1 : $"{version}0";

    public static object? VersionOf(object entity) => entity switch
    {
        Account account => account.Version,
        Member member => member.Stamp,
        LatticeRecord record => record[record.EntityType.Version!.Name],
        _ => throw new ArgumentOutOfRangeException(nameof(entity)),
    };

    public static void SetVersion(object entity, object? version)
    {
        switch (entity)
        {
            case Account account:
                account.Version = (long)version!;
                break;
            case Member member:
                member.Stamp = (string?)version;
                break;
            case LatticeRecord record:
                record[record.EntityType.Version!.Name] = version;
                break;
        }
    }

    public static string NameOf(object entity) => entity switch
    {
        Account account => account.Name,
        Member member => member.Name,
        LatticeRecord record => (string)record["Name"]!,
        _ => throw new ArgumentOutOfRangeException(nameof(entity)),
    };

    public static void Rename(object entity, string name)
    {
        switch (entity)
        {
            case Account account:
                account.Name = name;
                break;
            case Member member:
                member.Name = name;
                break;
            case LatticeRecord record:
                record["Name"] = name;
                break;
        }
    }

    // The write of the kind, insert, replace, upsert or delete by object, as a new write or as the repeat of the
    // operation ID given.
    public static Task<LatticeWriteResult> Write(ILatticeDatabase database, string kind, object entity, LatticeOperationId? repeatOf = null,
        CancellationToken cancellationToken = default) =>
        entity switch
        {
            LatticeRecord record => WriteRecord(database.Set(record.EntityType.Name), kind, record, repeatOf, cancellationToken),
            Account account => WriteEntity(database.Set<Account>(), kind, account, repeatOf, cancellationToken),
            Member member => WriteEntity(database.Set<Member>(), kind, member, repeatOf, cancellationToken),
            _ => throw new ArgumentOutOfRangeException(nameof(entity)),
        };

    // Adds the write of the kind to the batch.
    public static void Add(ILatticeWriteBatch batch, string kind, object entity)
    {
        switch (entity)
        {
            case LatticeRecord record:
                AddRecord(batch, kind, record);
                break;
            case Account account:
                AddEntity(batch, kind, account);
                break;
            case Member member:
                AddEntity(batch, kind, member);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(entity));
        }
    }

    private static Task<LatticeWriteResult> WriteRecord(ILatticeSet records, string kind, LatticeRecord record, LatticeOperationId? repeatOf,
        CancellationToken cancellationToken)
    {
        if (repeatOf is not { } id)
        {
            return kind switch
            {
                "insert" => records.InsertAsync(record, cancellationToken).AsTask(),
                "replace" => records.ReplaceAsync(record, cancellationToken).AsTask(),
                "upsert" => records.UpsertAsync(record, cancellationToken).AsTask(),
                "delete" => records.DeleteAsync(record, cancellationToken).AsTask(),
                _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "No such write."),
            };
        }

        return kind switch
        {
            "insert" => records.InsertAsync(record, id, cancellationToken).AsTask(),
            "replace" => records.ReplaceAsync(record, id, cancellationToken).AsTask(),
            "upsert" => records.UpsertAsync(record, id, cancellationToken).AsTask(),
            "delete" => records.DeleteAsync(record, id, cancellationToken).AsTask(),
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "No such write."),
        };
    }

    private static Task<LatticeWriteResult> WriteEntity<TEntity>(ILatticeSet<TEntity> entities, string kind, TEntity entity, LatticeOperationId? repeatOf,
        CancellationToken cancellationToken)
        where TEntity : class
    {
        if (repeatOf is not { } id)
        {
            return kind switch
            {
                "insert" => entities.InsertAsync(entity, cancellationToken).AsTask(),
                "replace" => entities.ReplaceAsync(entity, cancellationToken).AsTask(),
                "upsert" => entities.UpsertAsync(entity, cancellationToken).AsTask(),
                "delete" => entities.DeleteAsync(entity, cancellationToken).AsTask(),
                _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "No such write."),
            };
        }

        return kind switch
        {
            "insert" => entities.InsertAsync(entity, id, cancellationToken).AsTask(),
            "replace" => entities.ReplaceAsync(entity, id, cancellationToken).AsTask(),
            "upsert" => entities.UpsertAsync(entity, id, cancellationToken).AsTask(),
            "delete" => entities.DeleteAsync(entity, id, cancellationToken).AsTask(),
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "No such write."),
        };
    }

    private static void AddRecord(ILatticeWriteBatch batch, string kind, LatticeRecord record)
    {
        switch (kind)
        {
            case "insert":
                batch.Insert(record);
                break;
            case "replace":
                batch.Replace(record);
                break;
            case "upsert":
                batch.Upsert(record);
                break;
            case "delete":
                batch.Delete(record);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(kind), kind, "No such write.");
        }
    }

    private static void AddEntity<TEntity>(ILatticeWriteBatch batch, string kind, TEntity entity)
        where TEntity : class
    {
        switch (kind)
        {
            case "insert":
                batch.Insert(entity);
                break;
            case "replace":
                batch.Replace(entity);
                break;
            case "upsert":
                batch.Upsert(entity);
                break;
            case "delete":
                batch.Delete(entity);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(kind), kind, "No such write.");
        }
    }
}
