namespace Moltaro.Lattice.Tests.Indexes.BeginsWith.Probes;

// A member of a page that is an owned value, whose fields stand together in a key (PageSchema).
internal sealed record PageLine(Spelling? Kind, Spelling? Text, int Number);
