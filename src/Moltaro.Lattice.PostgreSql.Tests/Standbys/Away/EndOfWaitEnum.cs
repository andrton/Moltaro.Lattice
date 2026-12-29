namespace Moltaro.Lattice.PostgreSql.Tests.Standbys.Away;

// What ends the wait of a commit for the standby while the standby is still away (WaitingCall).
public enum EndOfWaitEnum
{
    // The token of the call: the driver sends a cancel request to the server.
    ByItsToken,

    // An administrator who cancels the statement; no token fires.
    ByAnAdministrator,

    // An administrator who ends the session.
    WithItsSession,
}
