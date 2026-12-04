namespace Moltaro.Lattice.Measurements.Report;

// How an offered operation ended.
internal enum OperationOutcomeEnum
{
    // It completed with its result.
    Completed,

    // The database refused it with an error.
    Refused,

    // It ended without a known outcome: a timeout, a cancellation, or the end of the run before it
    // completed.
    Uncertain,
}
