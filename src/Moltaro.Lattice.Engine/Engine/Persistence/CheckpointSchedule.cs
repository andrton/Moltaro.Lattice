using Moltaro.Lattice.Engine.Writes;

namespace Moltaro.Lattice.Engine.Persistence;

// The schedule of one checkpoint (docs/design/checkpoint-and-load.md, "Checkpoint", step 5), after
// PostgreSQL, tag REL_17_12, commit 702b3dc86d35bcc08c8e23cffa3c4d9fe9d32c85,
// src/backend/postmaster/checkpointer.c (IsCheckpointOnSchedule, CheckpointWriteDelay), PostgreSQL Licence;
// no code is ported. Only the task of the checkpoint uses it.
internal sealed class CheckpointSchedule
{
    // The share of the interval between two checkpoints in which one should end: the default of
    // PostgreSQL's checkpoint_completion_target.
    private const double CompletionTarget = 0.9;

    // How long one pause lasts before the schedule is read again, as the nap of CheckpointWriteDelay.
    private static readonly TimeSpan Nap = TimeSpan.FromMilliseconds(100);

    private readonly UnsavedChanges _unsaved;

    private readonly TimeSpan _age;

    private readonly long _started;

    private readonly CancellationToken _hurry;

    // When the checkpoint begins, after it took what the base is missing (UnsavedChanges.Take); once hurry
    // is cancelled it pauses no more.
    public CheckpointSchedule(UnsavedChanges unsaved, TimeSpan age, CancellationToken hurry)
    {
        _unsaved = unsaved;
        _age = age;
        _hurry = hurry;
        _started = unsaved.Time.GetTimestamp();
    }

    // The share of its work the checkpoint has done, from 0 to 1, which it sets as it goes.
    public double Done { get; set; }

    // Between two saves: pauses while the checkpoint is on schedule and not in a hurry.
    public async Task PauseWhileOnScheduleAsync(CancellationToken cancellationToken)
    {
        while (!_hurry.IsCancellationRequested && IsOnSchedule())
        {
            using var pause = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _hurry);
            try
            {
                await Task.Delay(Nap, _unsaved.Time, pause.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // The close ended the pause.
                return;
            }
        }
    }

    private bool IsOnSchedule()
    {
        var target = Done * CompletionTarget;
        var written = (double)_unsaved.BytesSinceTake / _unsaved.JournalBytes;
        var elapsed = _unsaved.Time.GetElapsedTime(_started) / _age;

        return target >= written && target >= elapsed;
    }
}
