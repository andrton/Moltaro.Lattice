namespace Moltaro.Lattice.Engine;

internal sealed partial class EngineDatabase
{
    public ValueTask<LatticeOperationStatus> GetOperationStatusAsync(
        LatticeOperationId id,
        CancellationToken cancellationToken = default)
    {
        if (!id.IsValid)
        {
            throw new ArgumentException("The default value is not an operation ID.", nameof(id));
        }

        throw new NotSupportedException("The engine does not yet retain write outcomes for safe retry.");
    }
}
