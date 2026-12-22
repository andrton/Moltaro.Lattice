using Microsoft.AspNetCore.Identity;
using Moltaro.Lattice.Access;

namespace Moltaro.Lattice.AspNet.Identity;

// The changes of what one user or role owns, kept until that object is saved and written with it in
// one batch. The version of the object protects them: every other save of what it owns gives it a new
// one, and then the batch is refused. A login and a passkey need that most. Their keys do not name
// their owner, so a change based on an older version could reach a record of somebody else.
internal sealed class KeptChanges(ILatticeDatabase database, string ownerField, string ownerIndex)
{
    // A batch takes one operation per entity, so the last change of a record is the one kept.
    private readonly Dictionary<(string EntityName, object Key), KeptChange> _changes = [];

    // The version the owner had when the first of the changes was made. A save at another one is refused.
    public string? OwnerVersion { get; private set; }

    // Whether a stored record of the owner was changed through Change or removed since nothing was kept,
    // even if it was added again later. The changes rest on the owner as it was stored then, which an
    // insert of the owner does not check. Once nothing is kept, the next StartAt clears it.
    public bool BasedOnStored { get; private set; }

    // Before a lookup or a change. The version is taken over only while nothing is kept.
    public void StartAt(string? ownerVersion)
    {
        if (_changes.Count == 0)
        {
            OwnerVersion = ownerVersion;
            BasedOnStored = false;
        }
    }

    // The record as the changes kept so far leave it.
    public LatticeRecord? Get(string entityName, object key)
    {
        if (_changes.TryGetValue((entityName, key), out var change))
        {
            return change.IsRemoval ? null : change.Record;
        }

        return database.Set(entityName).Get(key);
    }

    // The records of the owner as the changes kept so far leave them.
    public List<LatticeRecord> Find(string entityName, string ownerId)
    {
        var untouched = Stored(entityName, ownerId)
            .Where(record => !_changes.ContainsKey(IdOf(record)));
        var kept = _changes.Values
            .Where(change => !change.IsRemoval && change.Record.EntityType.Name == entityName)
            .Select(change => change.Record);

        return [.. untouched, .. kept];
    }

    // Adds a record whose key must be free. A taken key is refused with whenTaken, or without an
    // Identity error as the database reported it. Ask Restore first.
    public void Add(LatticeRecord record, IdentityError? whenTaken) =>
        _changes[IdOf(record)] = new KeptChange(record, IsNew: true, WhenTaken: whenTaken);

    // Stores a record of the owner, over the stored one if there is one. Only for a record whose key names
    // its owner or is generated, a token or a claim: it does not ask whose the stored one is.
    public void Put(LatticeRecord record) => _changes[IdOf(record)] = new KeptChange(record);

    // Changes a record of the owner that Get or Restore returned. One kept as new stays new, so it never
    // turns into a write over a record somebody else stored meanwhile. A stored one is written over.
    public void Change(LatticeRecord record)
    {
        var id = IdOf(record);
        if (_changes.TryGetValue(id, out var kept))
        {
            _changes[id] = kept with { Record = record };
            return;
        }

        _changes[id] = new KeptChange(record);
        BasedOnStored = true;
    }

    // Cancels a kept removal: the record is still stored and is returned. Null when none is kept.
    public LatticeRecord? Restore(string entityName, object key)
    {
        if (!_changes.TryGetValue((entityName, key), out var change) || !change.IsRemoval)
        {
            return null;
        }

        _changes.Remove((entityName, key));
        return change.Record;
    }

    // Removes a record that Get or Find returned. One that was never saved is only forgotten.
    public void Remove(LatticeRecord record)
    {
        var id = IdOf(record);
        _changes.Remove(id);

        var stored = database.Set(id.EntityName).Get(id.Key);
        if (stored is not null && Equals(stored[ownerField], record[ownerField]))
        {
            _changes[id] = new KeptChange(stored, IsRemoval: true);
            BasedOnStored = true;
        }
    }

    // For the delete of the owner: every stored record it owns is removed and no other change is left.
    // A read limit of the database ends this with an error, never with a part of the records.
    public void RemoveEverything(string ownerId, params ReadOnlySpan<string> entityNames)
    {
        _changes.Clear();
        foreach (var entityName in entityNames)
        {
            foreach (var record in Stored(entityName, ownerId))
            {
                _changes[IdOf(record)] = new KeptChange(record, IsRemoval: true);
            }
        }
    }

    // Commits the changes with the operation of the owner, the only one in the batch so far. A lost
    // race is then reported as such, whatever else the batch holds. A refusal that Identity has no
    // error for, and every other failure, reaches the caller as the database reported it.
    public async Task<IdentityResult> CommitAsync(
        ILatticeWriteBatch batch,
        Func<LatticeException, IdentityError?> errorOfOwner,
        CancellationToken cancellationToken)
    {
        KeptChange[] changes = [.. _changes.Values];
        foreach (var change in changes)
        {
            change.AddTo(batch);
        }

        try
        {
            await batch.CommitAsync(cancellationToken).ConfigureAwait(false);
            return IdentityResult.Success;
        }
        catch (LatticeException refusal) when (ErrorOf(refusal) is { } error)
        {
            return IdentityResult.Failed(error);
        }

        IdentityError? ErrorOf(LatticeException refusal) => refusal.OperationIndex switch
        {
            null => null,
            0 => errorOfOwner(refusal),
            { } index => refusal.Error == LatticeErrorEnum.DuplicateKey ? changes[index - 1].WhenTaken : null,
        };
    }

    private IEnumerable<LatticeRecord> Stored(string entityName, string ownerId) =>
        database.Set(entityName).Index(ownerIndex).Find(IndexKey.Equal(ownerId));

    private static (string EntityName, object Key) IdOf(LatticeRecord record) =>
        (record.EntityType.Name, IdentityRecords.KeyOf(record));
}
