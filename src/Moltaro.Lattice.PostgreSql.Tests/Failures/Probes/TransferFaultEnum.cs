namespace Moltaro.Lattice.PostgreSql.Tests.Failures.Probes;

// What becomes of a call to the store at a random moment of a step (TransferRun).
internal enum TransferFaultEnum
{
    None,

    // The connections end.
    Cut,

    // Nothing passes in either direction, and new connections get no answer.
    Silence,

    // Nothing more passes to the store.
    Deaf,

    // Nothing more passes from the store.
    Mute,

    // The path becomes slow.
    Slow,

    // An administrator ends the session of the leader, or every session of the master.
    EndLeader,
    EndSessions,

    // An administrator cancels what the leader runs.
    Cancel,

    // The tokens of the calls in progress fire.
    Token,
}
