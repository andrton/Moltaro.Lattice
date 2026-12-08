using System.Runtime.InteropServices;

namespace Moltaro.Lattice.Engine.Lifecycle;

// The word of an InstanceLifecycle, alone on its cache lines. Every read loads it (ReadEpochs.TryEnter).
// The value lies 128 bytes into the struct and the struct ends 124 bytes after it, so that no other field
// shares its line or the pair of lines a processor fetches together. 256 bytes.
//
// Measured on a rented ARM64 machine, 16 cores, a million reads by key through the class beside a writer,
// ten rounds: with the word in a small object of its own the reads took 3.6 % longer than with the mark
// inside ReadEpochs, longer in 8 rounds of 10; with the word here, 0.8 % longer, inside the 3.5 % between
// two builds of the same commit. Why the place matters is not established: this layout also moves the
// objects allocated after the lifecycle, and the figure does not tell the two apart.
//
// A type of its own, though Positions.SequenceLine has the same shape: that one holds a 64-bit value, a
// struct of explicit layout cannot be generic, and Positions depends on this folder, not this folder on
// it. Widening the word to share it would change the layout that was measured.
[StructLayout(LayoutKind.Explicit, Size = 256)]
internal struct LifecycleLine
{
    [FieldOffset(128)]
    public int Value;
}
