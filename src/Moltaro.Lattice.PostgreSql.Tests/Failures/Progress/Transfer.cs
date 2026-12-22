namespace Moltaro.Lattice.PostgreSql.Tests.Failures.Progress;

// The sizes and times of the tests of progress. A group is large above 2 MiB, the payload of one statement of the
// provider; the tests state that boundary themselves, apart from the code they test. At the rate of the proxy a
// working connection carries a statement in an eighth of an attempt timeout, so that a pause of a busy machine does
// not end the attempt.
internal static class Transfer
{
    public const int LargeGroupBytes = 2 * 1024 * 1024;

    public const int AttemptSeconds = 4;

    public const int BytesPerSecond = 2 * LargeGroupBytes;

    // What three attempt timeouts carry at that rate.
    public const int ThreeTimeouts = 3 * AttemptSeconds * BytesPerSecond;

    // Far enough from the large size that what a group carries beside its effects does not move it across.
    public const int Margin = 64 * 1024;

    public static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(AttemptSeconds);
}
