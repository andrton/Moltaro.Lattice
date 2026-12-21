using Moltaro.Lattice.TestSupport.Concurrency;

namespace Moltaro.Lattice.AspNet.Identity.Tests.Users;

// A validator of the application that a test directs. UserManager validates a user after it has told
// the store of a change and before it saves. Here a change can be left without a save, and several
// callers can be brought to the same point.
internal sealed class ControlledValidator : IUserValidator<AppUser>
{
    private const string Refusal = "RefusedByTheTest";

    private Func<Task<IdentityResult>> _answer = Accept;

    public Task<IdentityResult> ValidateAsync(UserManager<AppUser> manager, AppUser user) => _answer();

    // Makes a change that the store is told of and that is refused before the save.
    public async Task RefuseAsync(Func<Task<IdentityResult>> change)
    {
        _answer = () => Task.FromResult(IdentityResult.Failed(new IdentityError { Code = Refusal }));
        var result = await change();
        _answer = Accept;

        Assert.Equal(Refusal, Assert.Single(result.Errors).Code);
    }

    // From now on nobody saves until so many callers have told the store of their change.
    public void GatherBeforeSaving(int callers)
    {
        var arrived = 0;
        var everybody = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        _answer = async () =>
        {
            if (Interlocked.Increment(ref arrived) == callers)
            {
                everybody.SetResult();
            }

            await everybody.Task.WaitAsync(TestWait.Bound);
            return IdentityResult.Success;
        };
    }

    private static Task<IdentityResult> Accept() => Task.FromResult(IdentityResult.Success);
}
