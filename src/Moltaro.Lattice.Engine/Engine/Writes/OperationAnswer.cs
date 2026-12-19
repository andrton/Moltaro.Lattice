using Moltaro.Lattice.Access;
using Moltaro.Lattice.Access.Updates;
using Moltaro.Lattice.Replication.Forwarding;

namespace Moltaro.Lattice.Engine.Writes;

// A copy taken under Writes. It survives retirement while a matching caller
// receives its outcome, even when the caller must still wait on a child.
internal readonly record struct OperationAnswer(
    LatticeWriteResult Result,
    UpdateBitmap Updates,
    LatticeErrorEnum Error,
    int? Member,
    string? IndexName,
    long CompletedAt = 0,
    Exception? Transient = null,
    object? JoinedKey = null)
{
    public LatticeOperationStatus Status()
    {
        if (Error != default)
        {
            return new LatticeOperationStatus(LatticeOperationStateEnum.Rejected, error: Error,
                operationIndex: Member, indexName: IndexName);
        }

        if (!Result.Position.IsValid)
        {
            return new LatticeOperationStatus(LatticeOperationStateEnum.Pending);
        }

        var changes = new bool[Updates.Count];
        for (var command = 0; command < changes.Length; command++)
        {
            changes[command] = UpdateOutcome.HasBit(Updates.Bits, command);
        }

        return new LatticeOperationStatus(LatticeOperationStateEnum.Committed, Result, commandChanges: changes);
    }

    public Exception? Failure(in WriteSubmission submission)
    {
        if (Error == default)
        {
            // Cancellation at the commit boundary (docs/decisions/mutation-commands.md): a write fails cancelled only
            // when its own caller withdrew it before dispatch. A repeat that joined it is not cancelled but told to
            // repeat (docs/design/operation-retry-protocol.md, "A repeat of a withdrawn attempt").
            return Transient is OperationCanceledException ? Withdrawn() : Transient;
        }

        object? attempted = null;
        if (IndexName is { } name)
        {
            var key = Member is { } place ? submission.Members![place].Key : submission.Key;
            if (submission.Forwarded is { } origin)
            {
                var table = Member is { } index ? submission.Members![index].Table : submission.Table!;
                foreach (var item in table.Indexes)
                {
                    if (item.Definition.Name == name)
                    {
                        origin.IndexId = item.Definition.Id;
                        break;
                    }
                }
            }
            else
            {
                attempted = JoinedKey ?? key.AttemptedKey();
            }
        }

        return new LatticeException(Error, $"The original operation was rejected ({Error}). Nothing was written.")
        {
            OperationId = Result.OperationId,
            OperationIndex = Member,
            IndexName = IndexName,
            AttemptedKey = attempted,
        };
    }

    private static LatticeException Withdrawn() => new(LatticeErrorEnum.Unavailable,
        "The attempt this repeat joined was withdrawn before dispatch. Nothing was executed; repeat the write with the same operation ID.");
}
