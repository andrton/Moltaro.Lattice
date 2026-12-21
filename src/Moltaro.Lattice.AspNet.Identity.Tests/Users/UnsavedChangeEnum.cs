namespace Moltaro.Lattice.AspNet.Identity.Tests.Users;

// How UserManager reports a failure without a save, after it has told the store of a change.
public enum UnsavedChangeEnum
{
    // A validator of the application refused the user.
    RefusedByAValidator,

    // Of several roles, the next one was already held, or not held when it should be removed.
    StoppedAtAnotherRole,
}
