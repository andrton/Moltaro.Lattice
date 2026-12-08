using System.Runtime.InteropServices;

namespace Moltaro.Lattice.Engine.Lifecycle;

// The word of an InstanceLifecycle, alone on its cache lines. Every read loads it (ReadEpochs.TryEnter),
// so nothing that the publishing thread writes may share its line: a store to a line other processors
// hold makes each of them load the line again. The value lies 128 bytes into the struct and the struct
// ends 124 bytes after it, so that it does not share the pair of lines a processor fetches together
// either. 256 bytes, as SequenceLine.
//
// Measured on a rented ARM64 machine, 16 cores, a million reads by key through the class beside a writer,
// ten rounds: with the word in a small object of its own, it shared a pair of lines with the current
// epoch of ReadEpochs, which the publishing thread moves every few writes (RetiredMemory, at each look),
// and the reads took 3.6 % longer than with the mark inside ReadEpochs; alone on its lines, 0.8 % longer,
// inside the 3.5 % between two builds of the same commit.
[StructLayout(LayoutKind.Explicit, Size = 256)]
internal struct LifecycleLine
{
    [FieldOffset(128)]
    public int Value;
}
