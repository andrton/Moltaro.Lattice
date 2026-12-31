namespace Moltaro.Lattice.Engine.Entities;

// Marks the copy that accepts only some roots (IRootCopy.Accepts), so that the step of an ordinary search is compiled without
// the question (EntityTable.Step).
internal interface IHasConditions;
