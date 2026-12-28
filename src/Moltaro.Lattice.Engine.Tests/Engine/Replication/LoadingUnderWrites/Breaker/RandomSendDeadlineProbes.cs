using Moltaro.Lattice.Replication;
using Moltaro.Lattice.TestSupport.Lanes;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.LoadingUnderWrites.Breaker;

// Probes against "no send of the master ends a child for its time while the child loads, every send has its whole time from
// the moment the child is Ready, and none stays without an end after that". One thread and a controlled clock whose
// notifications come early, late and twice: a seed that fails fails again.
public sealed class RandomSendDeadlineProbes(ITestOutputHelper output)
{
    // Raised by hand for a long run.
    private static readonly int Seeds = LongRun.Number("LATTICE_BREAKER_SEEDS", 2_000);

    private static readonly int FirstSeed = LongRun.Number("LATTICE_BREAKER_SEED", 1);

    private const int Steps = 200;

    private static readonly long Interval = TimeSpan.FromMilliseconds(100).Ticks;

    [Fact]
    public void A_send_to_a_child_ends_by_its_time_exactly_when_the_child_does_not_load_and_by_the_grace_of_a_close_always()
    {
        var (ended, passedInALoad, endedByTheGrace) = (0, 0, 0);
        for (var seed = FirstSeed; seed < FirstSeed + Seeds; seed++)
        {
            var sends = new Sends(new Random(seed));
            try
            {
                for (var step = 0; step < Steps; step++)
                {
                    sends.Step();
                }
            }
            catch (Exception exception)
            {
                throw new InvalidOperationException($"Seed {seed}: {exception.Message}", exception);
            }

            ended += sends.Ended;
            passedInALoad += sends.PassedInALoad;
            endedByTheGrace += sends.EndedByTheGrace;
        }

        output.WriteLine($"{Seeds} seeds from {FirstSeed}: {ended} sends ended by their time, {endedByTheGrace} by the grace, and {passedInALoad} outlived it for a child that loads.");
        Assert.True(Seeds < 100 || (ended > 0 && passedInALoad > 0 && endedByTheGrace > 0));
    }

    // One connection after another, each with one send at a time, and what has to become of each.
    private sealed class Sends(Random random)
    {
        private ControlledTime _time = new();

        private PeerDeadline? _deadline;

        private readonly List<Action> _notifications = [];

        private long _now;

        private long _from;

        private bool _isSending;

        private bool _isLoading;

        private bool _graceIsOver;

        private int _resets;

        private string _last = "";

        public int Ended { get; private set; }

        public int PassedInALoad { get; private set; }

        public int EndedByTheGrace { get; private set; }

        private bool IsOver => _isSending && !_isLoading && _now - _from >= Interval;

        public void Step()
        {
            if (_deadline is null)
            {
                Connect();
            }

            switch (random.Next(10))
            {
                case 0 or 1:
                    Begin();
                    break;
                case 2 or 3:
                    Meet(progress: true);
                    break;
                case 4:
                    Meet(progress: false);
                    break;
                case 5:
                    BecomeReady();
                    break;
                case 6:
                    Notify();
                    break;
                case 7:
                    PassToTheTick();
                    break;
                case 8 when random.Next(6) == 0:
                    _graceIsOver = true;
                    break;
                default:
                    Pass(TimeSpan.FromMilliseconds(random.Next(1, 60)).Ticks);
                    break;
            }
        }

        private void Connect()
        {
            _time = new ControlledTime();
            (_now, _isSending, _graceIsOver, _resets) = (0, false, false, 0);
            _notifications.Clear();
            _deadline = new PeerDeadline(_time, TimeSpan.FromTicks(Interval), () => _resets++, _ => _graceIsOver);
            _isLoading = random.Next(4) != 0;
            if (_isLoading)
            {
                _deadline.Suspend();
            }
        }

        private void Begin()
        {
            _last = "a send begins";
            if (!_isSending)
            {
                _deadline!.Start();
                (_isSending, _from) = (true, _now);
            }
        }

        // The send looks whether it may go on, or the socket took a part of it or all.
        private void Meet(bool progress)
        {
            _last = progress ? "progress" : "a look";
            if (!_isSending)
            {
                return;
            }

            var ends = IsOver || _graceIsOver;
            var passed = _isLoading && _now - _from >= Interval;
            var more = random.Next(2) == 0;
            var failure = Record.Exception(() =>
            {
                if (progress)
                {
                    _deadline!.Progress(more);
                }
                else
                {
                    _deadline!.Admit();
                }
            });
            Assert.True(ends ? failure is TimeoutException : failure is null, $"{Told()}: the send had to {(ends ? "end" : "go on")}, and there was {failure?.Message ?? "no failure"}.");
            if (ends)
            {
                EndedByTheGrace += IsOver ? 0 : 1;
                End();
                return;
            }

            PassedInALoad += passed ? 1 : 0;
            if (progress)
            {
                (_isSending, _from) = (more, _now);
            }
        }

        private void BecomeReady()
        {
            _last = "Ready";
            if (_isLoading)
            {
                _isLoading = false;
                _deadline!.Resume();
                _from = _now;
            }
        }

        // A notification of the timer is taken now and comes later, or comes once more.
        private void Notify()
        {
            _last = "an old notification";
            if (_time.ArmedTimers == 1)
            {
                _notifications.Add(_time.QueueNotification());
            }

            if (_notifications.Count > 0 && random.Next(2) == 0)
            {
                var ends = IsOver;
                _notifications[random.Next(_notifications.Count)]();
                Expect(ends);
            }
        }

        private void Pass(long ticks)
        {
            _last = $"{ticks} ticks";
            _now += ticks;
            _time.Advance(TimeSpan.FromTicks(ticks));
            if (random.Next(3) == 0)
            {
                // The timer is late.
                return;
            }

            _time.DeliverDueTimers();
            Expect(IsOver);
        }

        // It goes on until the last tick of its time, and has ended a millisecond later at the latest.
        private void PassToTheTick()
        {
            if (!_isSending || _isLoading || IsOver)
            {
                return;
            }

            var left = _from + Interval - _now;
            PassWithTheTimer(left - 1);
            Expect(ends: false);
            PassWithTheTimer(1);
            if (_resets == 0)
            {
                PassWithTheTimer(TimeSpan.TicksPerMillisecond);
            }

            Expect(ends: true);
        }

        private void PassWithTheTimer(long ticks)
        {
            _last = $"{ticks} ticks with the timer";
            _now += ticks;
            _time.Advance(TimeSpan.FromTicks(ticks));
            _time.DeliverDueTimers();
        }

        private void Expect(bool ends)
        {
            Assert.True(_resets == (ends ? 1 : 0), $"{Told()}: the connection was reset {_resets} times, and its send had to {(ends ? "end" : "go on")}.");
            if (ends)
            {
                End();
            }
        }

        private void End()
        {
            Assert.True(_resets == 1, $"{Told()}: the send ended and reset the connection {_resets} times.");
            Ended += IsOver ? 1 : 0;
            _deadline!.Dispose();
            _deadline = null;
            _notifications.ForEach(notification => notification());
            Assert.True(_resets == 1 && _time.LiveTimers == 0, $"{Told()}: a connection that ended was reset again, or {_time.LiveTimers} timers are left.");
        }

        private string Told() => $"after {_last}, {_now - _from} ticks into a send, {(_isLoading ? "in a load" : "Ready")}{(_graceIsOver ? ", the grace over" : "")}";
    }
}
