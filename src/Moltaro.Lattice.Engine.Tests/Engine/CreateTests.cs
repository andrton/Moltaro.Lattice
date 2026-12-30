using Moltaro.Lattice.Schema;
using Moltaro.Lattice.TestSupport.Persistence;
using Moltaro.Lattice.TestSupport.Replication;

namespace Moltaro.Lattice.Engine.Tests.Engine;

public sealed class CreateTests
{
    private static readonly LatticeSchema Schema = LatticeSchema.Compile("""
        { "EntityTypes": [ { "Id": 1, "Name": "Note", "Fields": [ { "Id": 1, "Name": "Id", "Type": "Int64" } ], "PrimaryKey": [1] } ] }
        """);

    [Fact]
    public void Null_options_are_ArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(() => LatticeDatabase.Create(null!));
    }

    [Theory]
    [InlineData("a Durable master without a provider")]
    [InlineData("a Durable master with an infinite synchronization timeout")]
    [InlineData("a Durable child")]
    [InlineData("a child with a schema")]
    [InlineData("a child without the address of its master")]
    [InlineData("a master with a relative ListenUri")]
    [InlineData("a MemoryOnly master with a ListenUri and without a schema")]
    public void Invalid_options_are_InvalidConfiguration_before_open(string options)
    {
        var exception = Assert.Throws<LatticeException>(() => LatticeDatabase.Create(Invalid(options)));

        Assert.Equal(LatticeErrorEnum.InvalidConfiguration, exception.Error);
    }

    [Fact]
    public void MemoryOnly_master_is_created_without_being_opened()
    {
        using var database = LatticeDatabase.Create(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            Schema = Schema,
        });

        Assert.Equal(LatticeDatabaseStateEnum.Created, database.State);
    }

    [Fact]
    public void Master_with_a_ListenUri_and_a_child_are_created_without_being_opened()
    {
        using var master = LatticeDatabase.Create(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            Schema = Schema,
            ListenUri = LoopbackAddresses.NextListenUri(),
        });
        using var child = LatticeDatabase.Create(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            Role = LatticeRoleEnum.Child,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            MasterUri = new Uri("lattice://127.0.0.1:7400"),
        });

        Assert.Equal(LatticeDatabaseStateEnum.Created, master.State);
        Assert.Equal(LatticeDatabaseStateEnum.Created, child.State);
    }

    private static LatticeDatabaseOptions Invalid(string options) => options switch
    {
        "a Durable master without a provider" => new LatticeDatabaseOptions { DatabaseName = TestOptions.DatabaseName, Schema = Schema },
        "a Durable master with an infinite synchronization timeout" => new LatticeDatabaseOptions { DatabaseName = TestOptions.DatabaseName, PersistenceProvider = new UnusedPersistenceProvider(), SynchronizationTimeout = Timeout.InfiniteTimeSpan },
        "a Durable child" => new LatticeDatabaseOptions { DatabaseName = TestOptions.DatabaseName, Role = LatticeRoleEnum.Child, MasterUri = new Uri("lattice://127.0.0.1:7400") },
        "a child with a schema" => new LatticeDatabaseOptions { DatabaseName = TestOptions.DatabaseName, Role = LatticeRoleEnum.Child, PersistenceMode = LatticePersistenceModeEnum.MemoryOnly, MasterUri = new Uri("lattice://127.0.0.1:7400"), Schema = Schema },
        "a child without the address of its master" => new LatticeDatabaseOptions { DatabaseName = TestOptions.DatabaseName, Role = LatticeRoleEnum.Child, PersistenceMode = LatticePersistenceModeEnum.MemoryOnly },
        "a master with a relative ListenUri" => new LatticeDatabaseOptions { DatabaseName = TestOptions.DatabaseName, PersistenceMode = LatticePersistenceModeEnum.MemoryOnly, Schema = Schema, ListenUri = new Uri("master", UriKind.Relative) },
        "a MemoryOnly master with a ListenUri and without a schema" => new LatticeDatabaseOptions { DatabaseName = TestOptions.DatabaseName, PersistenceMode = LatticePersistenceModeEnum.MemoryOnly, ListenUri = new Uri("lattice://127.0.0.1:7400") },
        _ => throw new ArgumentOutOfRangeException(nameof(options), options, "No such options."),
    };
}
