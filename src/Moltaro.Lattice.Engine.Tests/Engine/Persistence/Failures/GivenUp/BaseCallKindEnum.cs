namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.GivenUp;

// The calls of a checkpoint that change the store, before they take effect there and after.
public enum BaseCallKindEnum
{
    Save,
    ArrivedSave,
    Move,
    ArrivedMove,
}
