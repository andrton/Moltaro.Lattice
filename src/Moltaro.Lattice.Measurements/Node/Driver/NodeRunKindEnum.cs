namespace Moltaro.Lattice.Measurements.Node.Driver;

// The runs of a node in a container that the driver starts.
internal enum NodeRunKindEnum
{
    // A run whose figures judge a gate: it needs a manifest that the owner approved, with the limits of
    // the container and the thresholds of the check of the machine, and a machine that the check admits.
    Gate,

    // A short run that shows the image builds and every side runs, its figures withheld: it needs the
    // limits of the container and nothing else of the manifest.
    Smoke,
}
