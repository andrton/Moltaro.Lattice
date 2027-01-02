using System.Buffers;
using Moltaro.Lattice.Engine.Entities;

namespace Moltaro.Lattice.Engine.Writes.Journaling;

// One effect of a journal entry as Journal reads it. An update is a replace whose body holds update
// commands; an insert or a replace holds the image of the root (BlockExport); a delete has no body.
internal readonly record struct JournalEffect(ChangeKindEnum Kind, bool IsUpdate, uint TypeId, uint Member,
    long LifetimeNumber, long LastMutation, ReadOnlySequence<byte> Body);
