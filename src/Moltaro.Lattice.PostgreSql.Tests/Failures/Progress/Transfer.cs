namespace Moltaro.Lattice.PostgreSql.Tests.Failures.Progress;

// The sizes and times of the tests of progress. The size above which a group is large is the provider's
// (PostgreSqlSession, beside the payload of one statement); the tests name it here. At the rate of the proxy a
// working connection carries a large group in half an attempt timeout.
internal static class Transfer
{
    public const int LargeGroupBytes = 2 * 1024 * 1024;

    public const int AttemptSeconds = 1;

    public const int BytesPerSecond = 2 * LargeGroupBytes / AttemptSeconds;

    // What three attempt timeouts carry at that rate.
    public const int ThreeTimeouts = 3 * AttemptSeconds * BytesPerSecond;

    // Far enough from the large size that what a group carries beside its effects does not move it across.
    public const int Margin = 64 * 1024;

    public static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(AttemptSeconds);
}
