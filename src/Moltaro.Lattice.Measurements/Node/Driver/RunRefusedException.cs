namespace Moltaro.Lattice.Measurements.Node.Driver;

// A run of the driver that the manifest does not allow (NodeDriver.Refusal), refused before anything
// runs. The program ends it with exit code 2; every other failure of the driver ends with 1.
internal sealed class RunRefusedException(string message) : Exception(message);
