namespace Moltaro.Lattice.PostgreSql.Tests.Standbys.Probes;

// What happens to the pair or to the way to it while a master writes (PairRun).
internal enum PairFaultEnum
{
    // An administrator cancels what every session of the store does, a commit that waits for the standby among it.
    Cancel,

    // An administrator ends the sessions of the store: all, or only the one that leads.
    EndSessions,
    EndLeader,

    // The first server is out of reach for a while.
    Cut,

    // The way back is silent for the connections open now, and what the server said comes later.
    Mute,

    // Nothing more is taken from the master, and new connections get no answer.
    Deaf,

    // What the master sends is held, new connections come through, and what was held arrives after them.
    Late,

    // The first server ends as in a crash and starts again.
    Restart,

    // The commits wait for a standby that nobody is, and then again for the one there is.
    OtherName,

    // The standby receives and shows nothing of it for a while.
    HeldReplay,

    // Another master opens the store.
    Competitor,
}
