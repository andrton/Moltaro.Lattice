namespace Moltaro.Lattice.Measurements.Scenarios.Children;

// The parts of the time of one load that a child does again, one after the other, from the loss until the child is Ready and
// current.
internal readonly record struct ReloadTimes(TimeSpan StillServing, TimeSpan Leaving, TimeSpan Freeing, TimeSpan Loading, TimeSpan Serving)
{
    public TimeSpan Whole => StillServing + Leaving + Freeing + Loading + Serving;
}
