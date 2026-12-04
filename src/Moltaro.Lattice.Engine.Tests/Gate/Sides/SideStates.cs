namespace Moltaro.Lattice.Engine.Tests.Gate.Sides;

// What the sides of LoadedSides held at the four points of the gate: their names, the engine first, and
// each point. AfterLoad and AfterChurn are the points the memory gate compares; Moved is the state the
// first pass of the churn trace leaves, where every indexed text has moved; AfterWrites follows a few
// cycles of the write trace.
internal sealed record SideStates(
    IReadOnlyList<string> Names,
    SidePoint AfterLoad,
    SidePoint Moved,
    SidePoint AfterChurn,
    SidePoint AfterWrites)
{
    public IEnumerable<SidePoint> Points => [AfterLoad, Moved, AfterChurn, AfterWrites];
}
