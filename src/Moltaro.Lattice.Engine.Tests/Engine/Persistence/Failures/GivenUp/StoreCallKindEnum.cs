namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.GivenUp;

// The calls of the engine in its turn of the store, by what they are for.
public enum StoreCallKindEnum
{
    Commit,
    ArrivedCommit,
    SettlingLookup,
    RepeatLookup,
    StatusLookup,
    Check,
    RecoveryQuestion,
    Removal,
    Rotation,
}
