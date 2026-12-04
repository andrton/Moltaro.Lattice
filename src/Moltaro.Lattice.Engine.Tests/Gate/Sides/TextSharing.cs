namespace Moltaro.Lattice.Engine.Tests.Gate.Sides;

// What a variant of the managed reference held for a sharing probe: whether the two roots hold the text
// as one instance, the text of the first one's instance, and whether that instance is UTF-8 bytes.
internal sealed record TextSharing(string Side, SharingProbe Probe, bool SameInstance, string Text, bool Utf8Bytes);
