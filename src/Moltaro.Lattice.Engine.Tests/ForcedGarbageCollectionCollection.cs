namespace Moltaro.Lattice.Engine.Tests;

// The test collection of the tests that force a garbage collection with GC.Collect, mostly to show that
// nothing holds an array, a block or a closed node any more. A forced collection is blocking and full: it
// pauses every thread of the test process, the threads of the tests that run in parallel included, for as
// long as it takes over the live heap of all of them. In the Debug suite of the engine that heap stood at
// about 0.9 GB: BuilderCollectionAtCloseTests forced 150 collections of about 0.4 s each while about 20
// other classes ran beside it, and the process stood paused 89% of the time for about 70 s, so that the
// bounds of other tests' waits expired on work that was not slow; the 17 other classes that force a
// collection do it 64 times between them, 0.1 to 0.6 s each. So the tests of this test collection run
// alone, never in parallel with another test. Every test class that forces a collection joins it, unless
// it is in ManagedAllocationCollection or WholeProcessAllocationCollection, whose tests already run alone,
// as HeadroomTests does.
[CollectionDefinition(DisableParallelization = true)]
public sealed class ForcedGarbageCollectionCollection;
