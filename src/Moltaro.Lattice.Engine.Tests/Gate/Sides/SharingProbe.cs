namespace Moltaro.Lattice.Engine.Tests.Gate.Sides;

// Two roots of one entity type that hold the same text in the same field: a Dictionary value, or a Plain
// value that repeats. A reference that shares such text holds it in both as one instance.
internal sealed record SharingProbe(string EntityType, object FirstKey, object SecondKey, string Field, string Text);
