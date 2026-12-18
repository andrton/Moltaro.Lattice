using Moltaro.Lattice.Engine.Writes;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Retirement.Breaker;

// Watches every removal of receipts a master asks of a ControlledProvider: the admission state the store holds
// retires the generation removed through, that generation never goes back, and every receipt it may remove has
// expired by the floor of that state (docs/design/operation-retry-protocol.md, "Expiry, cleanup and crash ordering").
// Then runs after the check, with the number of the call and the generation, and may fail the removal.
internal sealed class RemovalGuard
{
    private readonly ControlledProvider _provider;
    private long _lastThrough;

    public RemovalGuard(ControlledProvider provider)
    {
        _provider = provider;
        provider.Removing = CheckAsync;
    }

    public List<string> Violations { get; } = [];

    public int Calls { get; private set; }

    public Func<int, long, Task>? Then { get; set; }

    private Task CheckAsync(long through, CancellationToken cancellationToken)
    {
        Calls++;
        var state = AdmissionState.Open(_provider.Head, 0, TimeSpan.FromMinutes(1).Ticks);
        if (state.Retired < through)
        {
            Violations.Add($"Removal {Calls} through generation {through} while the store retires only through {state.Retired}.");
        }

        if (through < _lastThrough)
        {
            Violations.Add($"Removal {Calls} through generation {through} after one through {_lastThrough}.");
        }

        _lastThrough = through;
        foreach (var (id, receipt) in _provider.Receipts)
        {
            if (id.Generation <= through && receipt.Admission.ExpiresAt.UtcTicks > state.Floor)
            {
                Violations.Add($"Removal {Calls} through generation {through} may remove {id}, which expires at {receipt.Admission.ExpiresAt:O}, after the floor {new DateTimeOffset(state.Floor, TimeSpan.Zero):O}.");
            }
        }

        return Then?.Invoke(Calls, through) ?? Task.CompletedTask;
    }
}
