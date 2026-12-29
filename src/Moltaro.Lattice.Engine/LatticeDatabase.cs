using Moltaro.Lattice.Engine;

namespace Moltaro.Lattice;

/// <summary>
/// Entry point: creates and opens databases.
/// </summary>
public static class LatticeDatabase
{
    /// <summary>
    /// Validates the options and creates an instance without contacting the provider. Open it with
    /// <see cref="ILatticeDatabase.OpenAsync"/>.
    /// </summary>
    /// <remarks>
    /// Use this when the object must exist before the database is opened, for example to
    /// register it as a singleton and open it when the application starts. Otherwise
    /// <see cref="OpenAsync"/> does both steps.
    /// </remarks>
    /// <param name="options">The configuration of the database instance.</param>
    /// <exception cref="LatticeException">
    /// <see cref="LatticeErrorEnum.InvalidConfiguration"/>: the options are not valid.
    /// </exception>
    public static ILatticeDatabase Create(LatticeDatabaseOptions options)
    {
        EngineDatabase.Check(options);

        return new EngineDatabase(options, testInputs: null);
    }

    /// <summary>
    /// Creates a database instance and opens it. Completes when the database is
    /// <see cref="LatticeDatabaseStateEnum.Ready"/>; see <see cref="ILatticeDatabase.OpenAsync"/>.
    /// </summary>
    /// <param name="options">The configuration of the database instance.</param>
    /// <param name="cancellationToken">Cancels opening.</param>
    /// <exception cref="LatticeException">
    /// <see cref="LatticeErrorEnum.InvalidConfiguration"/> for invalid options, a new store
    /// without a schema or a master that cannot listen at its address.
    /// <see cref="LatticeErrorEnum.InvalidSchema"/> for a supplied schema with an unsupported
    /// layout or one that differs from the saved schema.
    /// <see cref="LatticeErrorEnum.Unavailable"/> for an occupied, unreachable or damaged
    /// store, one that did not confirm the open, as while a synchronous standby is away,
    /// insufficient capacity to load its catalog, an expired Durable open deadline
    /// or a failed child load.
    /// </exception>
    /// <exception cref="OperationCanceledException">Opening was cancelled.</exception>
    public static async ValueTask<ILatticeDatabase> OpenAsync(LatticeDatabaseOptions options, CancellationToken cancellationToken = default)
    {
        var database = Create(options);
        await database.OpenAsync(cancellationToken).ConfigureAwait(false);
        return database;
    }
}
