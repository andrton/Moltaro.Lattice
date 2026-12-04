using Moltaro.Lattice.Measurements.Report;
using Moltaro.Lattice.Measurements.Workload;

namespace Moltaro.Lattice.Engine.Tests.Gate.Report;

// The latencies of the early figure of the small-read gate (docs/design/performance-requirements.md,
// "Accepted ordinary latency targets" and "Accepted measurement conditions"): p50, p95, p99 and the
// maximum per class, the reads by identifier and by exact index judged together, the range reads, the
// view reads, the single-root writes and the batches each apart and never mixed; offered, completed,
// refused and uncertain counts; and a slow or failed operation stays in the denominator. A percentile is
// the nearest rank. An operation in flight when the run ends is recorded as uncertain with the time to the
// end of the run. Synthetic latencies; nothing is timed here.
public sealed class LatencyRecorderTests
{
    private static readonly TimeSpan Fast = TimeSpan.FromMilliseconds(1);

    [Theory]
    [InlineData(nameof(ReadClassEnum.Identifier), nameof(LatencyClassEnum.JudgedReads))]
    [InlineData(nameof(ReadClassEnum.ExactIndex), nameof(LatencyClassEnum.JudgedReads))]
    [InlineData(nameof(ReadClassEnum.Range), nameof(LatencyClassEnum.RangeReads))]
    [InlineData(nameof(ReadClassEnum.View), nameof(LatencyClassEnum.ViewReads))]
    public void Reads_by_identifier_and_by_exact_index_are_judged_together_and_every_other_read_class_apart(string read, string reported)
    {
        Assert.Equal(Enum.Parse<LatencyClassEnum>(reported), LatencyRecorder.ClassOf(Enum.Parse<ReadClassEnum>(read)));
    }

    [Theory]
    [InlineData(nameof(WriteCallKindEnum.UserAssignment), nameof(LatencyClassEnum.SingleRootWrites))]
    [InlineData(nameof(WriteCallKindEnum.SettingSave), nameof(LatencyClassEnum.SingleRootWrites))]
    [InlineData(nameof(WriteCallKindEnum.UserGroupBatch), nameof(LatencyClassEnum.Batches))]
    public void Single_root_writes_and_batches_are_reported_apart(string call, string reported)
    {
        Assert.Equal(Enum.Parse<LatencyClassEnum>(reported), LatencyRecorder.ClassOf(Enum.Parse<WriteCallKindEnum>(call)));
    }

    [Theory]
    [InlineData(nameof(ReadClassEnum.Identifier), nameof(LatencyClassEnum.IdentifierReads))]
    [InlineData(nameof(ReadClassEnum.ExactIndex), nameof(LatencyClassEnum.ExactIndexReads))]
    public void A_judged_read_is_counted_in_the_judged_reads_and_on_the_line_of_its_own_kind(string read, string line)
    {
        var recorder = new LatencyRecorder();

        var ticket = recorder.Offer(Enum.Parse<ReadClassEnum>(read), TimeSpan.Zero);
        recorder.Record(ticket, OperationOutcomeEnum.Completed, Fast);

        Assert.Equal((1L, 1L, Fast), (recorder.Summary(LatencyClassEnum.JudgedReads).Offered, recorder.Summary(LatencyClassEnum.JudgedReads).Completed, recorder.Summary(LatencyClassEnum.JudgedReads).Maximum));
        Assert.Equal((1L, 1L, Fast), (recorder.Summary(Enum.Parse<LatencyClassEnum>(line)).Offered, recorder.Summary(Enum.Parse<LatencyClassEnum>(line)).Completed, recorder.Summary(Enum.Parse<LatencyClassEnum>(line)).Maximum));
    }

    [Fact]
    public void A_judged_read_in_flight_at_the_end_of_the_run_is_uncertain_on_both_of_its_lines()
    {
        var recorder = new LatencyRecorder();

        recorder.Offer(ReadClassEnum.Identifier, TimeSpan.Zero);
        recorder.EndRun(Fast);

        Assert.Equal(1, recorder.Summary(LatencyClassEnum.JudgedReads).Uncertain);
        Assert.Equal(1, recorder.Summary(LatencyClassEnum.IdentifierReads).Uncertain);
    }

    [Theory]
    [InlineData(nameof(ReadClassEnum.Range), nameof(LatencyClassEnum.RangeReads))]
    [InlineData(nameof(ReadClassEnum.View), nameof(LatencyClassEnum.ViewReads))]
    public void Another_read_is_counted_once_in_its_class(string read, string reported)
    {
        var recorder = new LatencyRecorder();

        var ticket = recorder.Offer(Enum.Parse<ReadClassEnum>(read), TimeSpan.Zero);
        recorder.Record(ticket, OperationOutcomeEnum.Completed, Fast);

        Assert.All(Enum.GetValues<LatencyClassEnum>(),
            latencyClass => Assert.Equal(latencyClass == Enum.Parse<LatencyClassEnum>(reported) ? 1 : 0, recorder.Summary(latencyClass).Offered));
    }

    [Fact]
    public void Slow_and_failed_operations_stay_in_the_denominator_of_every_percentile()
    {
        var recorder = new LatencyRecorder();
        Record(recorder, LatencyClassEnum.JudgedReads, OperationOutcomeEnum.Completed, Fast, 98);
        Record(recorder, LatencyClassEnum.JudgedReads, OperationOutcomeEnum.Refused, TimeSpan.FromMilliseconds(50), 1);
        Record(recorder, LatencyClassEnum.JudgedReads, OperationOutcomeEnum.Uncertain, TimeSpan.FromMilliseconds(60), 1);

        var summary = recorder.Summary(LatencyClassEnum.JudgedReads);

        // Of 100 operations the 99th by rank is the refused one: without it the p99 would be 1 ms.
        Assert.Equal(TimeSpan.FromMilliseconds(50), summary.P99);
        Assert.Equal(TimeSpan.FromMilliseconds(60), summary.Maximum);
        Assert.Equal(Fast, summary.P95);
        Assert.Equal(Fast, summary.P50);
        Assert.Equal((100L, 98L, 1L, 1L), (summary.Offered, summary.Completed, summary.Refused, summary.Uncertain));
    }

    [Fact]
    public void A_percentile_is_the_nearest_rank_of_the_recorded_latencies()
    {
        var recorder = new LatencyRecorder();

        for (var milliseconds = 1; milliseconds <= 200; milliseconds++)
        {
            Record(recorder, LatencyClassEnum.RangeReads, OperationOutcomeEnum.Completed, TimeSpan.FromMilliseconds(milliseconds), 1);
        }

        var summary = recorder.Summary(LatencyClassEnum.RangeReads);

        Assert.Equal(TimeSpan.FromMilliseconds(100), summary.P50);
        Assert.Equal(TimeSpan.FromMilliseconds(190), summary.P95);
        Assert.Equal(TimeSpan.FromMilliseconds(198), summary.P99);
        Assert.Equal(TimeSpan.FromMilliseconds(200), summary.Maximum);
    }

    [Fact]
    public void The_classes_are_never_mixed()
    {
        var recorder = new LatencyRecorder();
        Record(recorder, LatencyClassEnum.JudgedReads, OperationOutcomeEnum.Completed, Fast, 100);
        Record(recorder, LatencyClassEnum.RangeReads, OperationOutcomeEnum.Completed, TimeSpan.FromSeconds(1), 100);
        Record(recorder, LatencyClassEnum.Batches, OperationOutcomeEnum.Refused, TimeSpan.FromSeconds(2), 3);

        Assert.Equal(Fast, recorder.Summary(LatencyClassEnum.JudgedReads).Maximum);
        Assert.Equal(100, recorder.Summary(LatencyClassEnum.JudgedReads).Offered);
        Assert.Equal(TimeSpan.FromSeconds(1), recorder.Summary(LatencyClassEnum.RangeReads).P50);
        Assert.Equal(3, recorder.Summary(LatencyClassEnum.Batches).Refused);
        Assert.Equal(0, recorder.Summary(LatencyClassEnum.SingleRootWrites).Offered);
        Assert.Equal(TimeSpan.Zero, recorder.Summary(LatencyClassEnum.ViewReads).Maximum);
    }

    [Fact]
    public void An_offered_operation_that_never_ended_is_counted_as_offered_and_not_as_completed()
    {
        var recorder = new LatencyRecorder();
        recorder.Offer(LatencyClassEnum.SingleRootWrites, TimeSpan.Zero);
        Record(recorder, LatencyClassEnum.SingleRootWrites, OperationOutcomeEnum.Completed, Fast, 1);

        var summary = recorder.Summary(LatencyClassEnum.SingleRootWrites);

        Assert.Equal(2, summary.Offered);
        Assert.Equal(1, summary.Completed);
    }

    [Fact]
    public void An_operation_in_flight_at_the_end_of_the_run_is_uncertain_and_stays_in_the_denominator()
    {
        var recorder = new LatencyRecorder();
        Record(recorder, LatencyClassEnum.Batches, OperationOutcomeEnum.Completed, Fast, 98);
        recorder.Offer(LatencyClassEnum.Batches, TimeSpan.Zero);
        recorder.Offer(LatencyClassEnum.Batches, TimeSpan.FromMilliseconds(10));

        recorder.EndRun(TimeSpan.FromMilliseconds(70));
        var summary = recorder.Summary(LatencyClassEnum.Batches);

        // The two in flight took 70 and 60 ms to the end of the run: of 100 operations the 99th by rank.
        Assert.Equal((100L, 98L, 0L, 2L), (summary.Offered, summary.Completed, summary.Refused, summary.Uncertain));
        Assert.Equal(TimeSpan.FromMilliseconds(60), summary.P99);
        Assert.Equal(TimeSpan.FromMilliseconds(70), summary.Maximum);
        Assert.Equal(0, recorder.Summary(LatencyClassEnum.JudgedReads).Offered);
    }

    [Fact]
    public async Task Operations_recorded_by_many_threads_at_once_are_all_counted()
    {
        var recorder = new LatencyRecorder();

        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => Record(recorder, LatencyClassEnum.ViewReads, OperationOutcomeEnum.Completed, Fast, 10_000))));

        var summary = recorder.Summary(LatencyClassEnum.ViewReads);

        Assert.Equal(80_000, summary.Offered);
        Assert.Equal(80_000, summary.Completed);
    }

    private static void Record(LatencyRecorder recorder, LatencyClassEnum latencyClass, OperationOutcomeEnum outcome, TimeSpan latency, int count)
    {
        for (var operation = 0; operation < count; operation++)
        {
            var ticket = recorder.Offer(latencyClass, TimeSpan.Zero);
            recorder.Record(ticket, outcome, latency);
        }
    }
}
