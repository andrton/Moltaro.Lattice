using Moltaro.Lattice.Engine;
using Moltaro.Lattice.TestSupport.Positions;

namespace Moltaro.Lattice.Tests;

internal static class TestData
{
    // User and Tag have .NET classes. Setting has none and is used only by name.
    // User has an index on one field and an index on two; Setting has an index too.
    public const string SchemaJson = """
        {
          "SchemaVersion": 3,
          "EntityTypes": [
            {
              "Id": 1,
              "Name": "User",
              "ClrType": "Moltaro.Lattice.Tests.User",
              "Fields": [
                { "Id": 1, "Name": "Id", "Type": "Int64" },
                { "Id": 2, "Name": "Name", "Type": "String" },
                { "Id": 3, "Name": "Email", "Type": "String", "Nullable": true },
                { "Id": 4, "Name": "Age", "Type": "Int32", "Nullable": true },
                { "Id": 5, "Name": "Enabled", "Type": "Boolean" }
              ],
              "PrimaryKey": [1],
              "Indexes": [
                { "Id": 1, "Name": "ByEmail", "Fields": [3] },
                { "Id": 2, "Name": "ByAgeAndName", "Fields": [4, 2] }
              ]
            },
            {
              "Id": 2,
              "Name": "Tag",
              "ClrType": "Moltaro.Lattice.Tests.Tag",
              "Fields": [
                { "Id": 1, "Name": "Name", "Type": "String" },
                { "Id": 2, "Name": "Color", "Type": "String" }
              ],
              "PrimaryKey": [1]
            },
            {
              "Id": 3,
              "Name": "Setting",
              "Fields": [
                { "Id": 1, "Name": "Name", "Type": "String" },
                { "Id": 2, "Name": "Value", "Type": "String" },
                { "Id": 3, "Name": "Priority", "Type": "Int32" },
                { "Id": 4, "Name": "Payload", "Type": "Binary", "Nullable": true }
              ],
              "PrimaryKey": [1],
              "Indexes": [
                { "Id": 1, "Name": "ByPriority", "Fields": [3] }
              ]
            }
          ]
        }
        """;

    public static readonly LatticeSchema Schema = LatticeSchema.Compile(SchemaJson);

    // A master whose socket the system refuses fails its open with the state of the system in the
    // message (ListenFailure).
    public static ValueTask<ILatticeDatabase> OpenMasterAsync(Uri? listenUri = null, LatticeSchema? schema = null) =>
        OpenAsync(LatticeDatabase.Create(MasterOptions(listenUri, schema)));

    // A master at a port the test holds takes the socket of the port as its listener, so that no other
    // socket can take the port in between (exception X1).
    public static ValueTask<ILatticeDatabase> OpenMasterAsync(ListeningPort port) =>
        OpenAsync(EngineDatabase.Create(MasterOptions(port.Address, null), new EngineTestInputs { Listener = port.Socket }));

    private static LatticeDatabaseOptions MasterOptions(Uri? listenUri, LatticeSchema? schema) => new()
    {
        DatabaseName = TestOptions.DatabaseName,
        PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
        Schema = schema ?? Schema,
        ListenUri = listenUri,
    };

    private static async ValueTask<ILatticeDatabase> OpenAsync(ILatticeDatabase master)
    {
        await ListenFailure.ExplainAsync(master.OpenAsync().AsTask());
        return master;
    }

    // A child of the master at the address. Its waits for a position, the wait of a write it forwards for
    // its application among them, and the waits of its reads for a reload have the patience of a test
    // (TestWait): a test expects them to end, and a busy machine can hold a child behind for longer than
    // the defaults of the options. A test that states what such a timeout does gives its own value.
    public static ValueTask<ILatticeDatabase> OpenChildAsync(Uri masterUri, CancellationToken cancellationToken = default) =>
        OpenChildAsync(
            new LatticeDatabaseOptions
            {
                DatabaseName = TestOptions.DatabaseName,
                Role = LatticeRoleEnum.Child,
                PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
                MasterUri = masterUri,
                SynchronizationTimeout = TestWait.Bound,
                ReloadReadTimeout = TestWait.Bound,
            },
            cancellationToken);

    // Opens a child. One its master did not let through in time fails its open with the state of the system in the message
    // (ListenFailure).
    public static async ValueTask<ILatticeDatabase> OpenChildAsync(LatticeDatabaseOptions options, CancellationToken cancellationToken = default)
    {
        var child = LatticeDatabase.Create(options);

        await ListenFailure.ExplainChildAsync(child.OpenAsync(cancellationToken).AsTask());
        return child;
    }

    public static ILatticeSet<User> Users(this ILatticeDatabase database) => database.Set<User>();

    // The position of the same history with the next sequence: ahead of a database that is at the
    // given position, which only a caller can make up. It is made up from the text of the position,
    // whose form the documentation does not describe: the sequence follows its last hyphen, in 16
    // hexadecimal digits, as LatticePosition.ToString writes it (PositionSequence).
    public static LatticePosition Ahead(LatticePosition position)
    {
        var text = position.ToString();
        var separator = text.LastIndexOf('-');

        return LatticePosition.Parse($"{text[..separator]}-{PositionSequence.Of(position) + 1:x16}");
    }

    public static async Task<LatticeException> ExpectErrorAsync(LatticeErrorEnum expected, Func<ValueTask<LatticeWriteResult>> write)
    {
        var exception = await Assert.ThrowsAsync<LatticeException>(async () => await write());
        Assert.Equal(expected, exception.Error);
        return exception;
    }

    public static void ExpectError(LatticeErrorEnum expected, Action action)
    {
        var exception = Assert.Throws<LatticeException>(action);
        Assert.Equal(expected, exception.Error);
    }

    // A write refused by the validation of an entity, with the field named.
    public static async Task ExpectValidationFailedAsync(string field, Func<ValueTask<LatticeWriteResult>> write)
    {
        var exception = await ExpectErrorAsync(LatticeErrorEnum.ValidationFailed, write);
        Assert.Contains(field, exception.Message, StringComparison.Ordinal);
    }

    // An operation that adding to a write batch refuses by the validation of an entity, with the
    // field named.
    public static void ExpectValidationFailed(string field, Action add)
    {
        var exception = Assert.Throws<LatticeException>(add);
        Assert.Equal(LatticeErrorEnum.ValidationFailed, exception.Error);
        Assert.Contains(field, exception.Message, StringComparison.Ordinal);
    }
}
