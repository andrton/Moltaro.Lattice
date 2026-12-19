using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Persistence;
using Moltaro.Lattice.Engine.Tests.Engine.Replication;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.TestSupport.Replication;

namespace Moltaro.Lattice.Engine.Tests.Engine.Versions.Breaker;

// The schema of the breaker's probes of versions on the entity: Account has an Int64 version, Member a String
// version, each an index on Name. Both are used through their class and by name.
internal static class VersionedSchema
{
    public static LatticeSchema Schema { get; } = LatticeSchema.Compile($$"""
        {
          "EntityTypes": [
            {
              "Id": 1, "Name": "Account", "ClrType": "{{typeof(Account).FullName}}", "Version": "Version",
              "Fields": [
                { "Id": 1, "Name": "Id", "Type": "Int64" },
                { "Id": 2, "Name": "Name", "Type": "String" },
                { "Id": 3, "Name": "Version", "Type": "Int64" }
              ],
              "PrimaryKey": [1],
              "Indexes": [ { "Id": 1, "Name": "ByName", "Fields": [2] } ]
            },
            {
              "Id": 2, "Name": "Member", "ClrType": "{{typeof(Member).FullName}}", "Version": "Stamp",
              "Fields": [
                { "Id": 1, "Name": "Id", "Type": "String" },
                { "Id": 2, "Name": "Name", "Type": "String" },
                { "Id": 3, "Name": "Stamp", "Type": "String", "Nullable": true }
              ],
              "PrimaryKey": [1],
              "Indexes": [ { "Id": 1, "Name": "ByName", "Fields": [2] } ]
            }
          ]
        }
        """);

    // A MemoryOnly master that listens for children, with the persistence step and the capture of operation IDs
    // given.
    public static async Task<EngineDatabase> OpenMasterAsync(HeldPersistence? storage = null, Action<LatticeOperationId>? capture = null)
    {
        var master = EngineDatabase.Create(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            Schema = Schema,
            ListenUri = MasterAndChild.Loopback,
            OperationSubmitting = capture,
        }, new EngineTestInputs { Persistence = storage });

        await master.OpenAsync().AsTask().WaitAsync(TestWait.Bound);
        return master;
    }

    // A Durable master of the store that listens for children, with no checkpoint of its own.
    public static async Task<EngineDatabase> OpenDurableMasterAsync(ControlledProvider provider, Action<LatticeOperationId>? capture = null)
    {
        var master = EngineDatabase.Create(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceProvider = provider,
            Schema = Schema,
            ListenUri = MasterAndChild.Loopback,
            OperationSubmitting = capture,
            OpenTimeout = TestWait.Bound,
        }, new EngineTestInputs { DisableBackgroundMaintenance = true });

        await master.OpenAsync().AsTask().WaitAsync(TestWait.Bound);
        return master;
    }

    // A child of the master whose waits, among them that of a write it forwards for its application, outlast the
    // bound of the tests, with the capture of the operation IDs it gives its writes.
    public static Task<EngineDatabase> OpenChildAsync(EngineDatabase master, Action<LatticeOperationId>? capture = null)
    {
        var options = ReplicationNodes.ChildWaitingBeyondTheBound(master.ListenUri!);

        return ReplicationNodes.OpenChildAsync(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            Role = options.Role,
            PersistenceMode = options.PersistenceMode,
            MasterUri = options.MasterUri,
            SynchronizationTimeout = options.SynchronizationTimeout,
            OperationSubmitting = capture,
        }, new EngineTestInputs());
    }

    public static LatticeRecord AccountRecord(ILatticeSet accounts, long id, string name) =>
        new(accounts.EntityType) { ["Id"] = id, ["Name"] = name };

    public static LatticeRecord MemberRecord(ILatticeSet members, string id, string name) =>
        new(members.EntityType) { ["Id"] = id, ["Name"] = name };

    // The code of the LatticeException the write ends with, or null when it succeeds.
    public static async Task<LatticeErrorEnum?> OutcomeOf(Task<LatticeWriteResult> write)
    {
        try
        {
            await write.WaitAsync(TestWait.Bound);
            return null;
        }
        catch (LatticeException exception)
        {
            return exception.Error;
        }
    }

    // Bound to Account: an Int64 key and an Int64 version.
    internal sealed class Account
    {
        public long Id { get; set; }

        public string Name { get; set; } = "";

        public long Version { get; set; }
    }

    // Bound to Member: a String key and a nullable String version.
    internal sealed class Member
    {
        public string Id { get; set; } = "";

        public string Name { get; set; } = "";

        public string? Stamp { get; set; }
    }
}
