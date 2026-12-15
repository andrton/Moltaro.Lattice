using Moltaro.Lattice.Engine.Writes;

namespace Moltaro.Lattice.Engine.Persistence;

// The schedule of one checkpoint, after PostgreSQL's (checkpointer.c, IsCheckpointOnSchedule and
// CheckpointWriteDelay; PostgreSQL Licence). A checkpoint is on schedule while the share of its work done,
// scaled by the completion target, is at least the share of CheckpointAge elapsed since it began and the
// share of CheckpointJournalBytes written since it began: the two triggers of the next checkpoint. On
// schedule it pauses between its saves, a nap at a time, so that its writes spread over the interval and
// leave the store to the commits of the journal; behind, it saves without pausing, so that it keeps up
// with the writes. A checkpoint in a hurry, of a close or of a test, never pauses. Only the task of the
// checkpoint uses it (docs/design/checkpoint-and-load.md, "Checkpoint").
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
