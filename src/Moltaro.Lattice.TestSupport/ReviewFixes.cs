namespace Moltaro.Lattice.TestSupport;

// The one reason of the tests of the review fixes that are written before the code they test: the check of
// the counts at recovery, the memory of a refused checkpoint, the retirement of receipts, the kept pieces of a
// child and the checks of a forwarded request.
internal static class ReviewFixes
{
    public const string NotImplemented = "The fixes of the review of the durable master and of forwarding are not implemented yet.";
}
