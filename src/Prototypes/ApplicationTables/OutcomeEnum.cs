namespace ApplicationTables;

internal enum OutcomeEnum
{
    // Saved, and this node sees it.
    Done,

    // Saved, but the node did not see it in time, or stopped waiting. Never repeated.
    SavedLate,

    // There is not enough, and the table says so too.
    Refused,

    // Nothing was saved: no lock, no connection, or a failure before the commit.
    NotSaved,

    // The connection ended during the commit.
    Unknown,
}
