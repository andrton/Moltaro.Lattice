namespace Moltaro.Lattice.PostgreSql.Tests.Failures.Probes;

// When a cancel sets out for a moment of the server (CommittedErrorProbes), as milliseconds after the gate opens. How long it
// is on its way is not known, so each miss moves it: further while the misses are on the same side, less once they change it.
internal sealed class CancelAim
{
    // A quarter of the moment, which lasts 100 ms.
    private const int LeastStep = 25;

    private int _after = 20;

    private int _step = 100;

    private bool? _early;

    public int Wait => Math.Max(0, _after);

    // How much later than the cancel sets out the gate has to open.
    public int Lead => Math.Max(0, -_after);

    // A cancel that came early ended the commit, and one that came late met none.
    public void Missed(bool early)
    {
        _step = early == _early ? 2 * _step : Math.Max(LeastStep, _step / 2);
        _early = early;
        _after += early ? _step : -_step;
    }
}
