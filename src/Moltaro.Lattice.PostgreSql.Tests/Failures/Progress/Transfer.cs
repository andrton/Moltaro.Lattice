namespace Moltaro.Lattice.PostgreSql.Tests.Failures.Progress;

// The sizes and times of the tests of progress. A group is large above 2 MiB, the payload of one statement of the
// provider; the tests state that boundary themselves, apart from the code they test.
internal static class Transfer
{
    public const int LargeGroupBytes = 2 * 1024 * 1024;

    // Longer than a pause of a slow path: the port of a container of Docker on Windows carried as little as 0.3 MiB/s,
    // less than 4 most of the time, and paused for up to 6.2 s. It also covers a silence of the provider at the end of a transfer, while up to
    // 4 MiB still lie in the send buffer of the system (Linux): 8 s at this rate, which the default of 5 s does not cover.
    public const int AttemptSeconds = 12;

    public const int BytesPerSecond = LargeGroupBytes / 4;

    // What three attempt timeouts carry at that rate.
    public const int ThreeTimeouts = 3 * AttemptSeconds * BytesPerSecond;

    // Far enough from the large size that what a group carries beside its effects does not move it across.
    public const int Margin = 64 * 1024;

    public static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(AttemptSeconds);

    // The bound of a wait for a whole transfer, which takes more than a minute on such a path.
    public static readonly TimeSpan Bound = TimeSpan.FromMinutes(3);
}
