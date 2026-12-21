namespace Moltaro.Lattice.AspNet.Identity.Tests.Users;

// What a user owns besides its own fields: an entity type each.
public enum UserPartEnum
{
    Role,
    Claim,
    Login,
    Token,
}
