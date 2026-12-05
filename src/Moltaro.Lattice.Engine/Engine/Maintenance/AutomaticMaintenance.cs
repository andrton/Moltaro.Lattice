using Moltaro.Lattice.Storage;
using Moltaro.Lattice.Storage.Allocation;

namespace Moltaro.Lattice.Engine.Maintenance;

// One node's bounded maintenance (docs/design/arena-protocol.md, "Reclamation and
// relocation"). Each admitted turn first frees, oldest first, the retired items that
// no read can still reach, within its reclamation work units ("Deferred
// reclamation"), and then seeks existing capacity for at most one move.
//
// The search walks the arena by coordinate: a region numbered across the segments,
// (segment slot - 1) * regions per segment + region index (Arena.RelocationCoordinates).
// A sweep covers the coordinates below its extent, the number of coordinates below
// the next unused segment slot when the sweep starts. A move goes to a vacancy: a
// region assigned to the size class of the block with a free slot, in an earlier
// segment by the region rule, or in a denser segment by the segment rule.
//
// The writes lock protects the cursors. Across unlock a turn keeps only coordinates,
// the source address and its expected owner and kind, never a reference into the
// arena, and the mover verifies them against the current blocks.
internal sealed class AutomaticMaintenance(
    Action? beforeTextMigrationPageAllocation = null, Action? beforeRootReclamationAllocation = null)
{
    public const int SelectionWorkLimit = 128;

    public const int ReclamationWorkLimit = 64;

    private long _extent;
    private long _region;
    private int _slot = -1;

    private ArenaAddress _source;
    private RootHandle _owner;
    private BlockKindEnum _kind;
    private int _sizeClass;
    private long _destination;

    public void Run(DatabaseParts parts) => _ = Step(parts);

    public MaintenanceTurnSample Step(DatabaseParts parts)
    {
        var arena = parts.Arena;
        var segments = arena.Counters.Segments;
        // Text work gets one unit first, even when the drain of the retirement queue
        // could use every unit. An idle text table leaves all the units to the drain.
        var textWork = arena.Texts.MaintainBackground(1, beforeTextMigrationPageAllocation, out var deferred);
        var reclaimed = parts.Retired.DrainStep(ReclamationWorkLimit - textWork, beforeRootReclamationAllocation);
        var remaining = ReclamationWorkLimit - textWork - reclaimed;
        if (!deferred && remaining != 0)
        {
            textWork += arena.Texts.MaintainBackground(remaining, beforeTextMigrationPageAllocation, out _);
        }
        arena.ReleaseCollectionTail();
        var work = 0;
        var candidates = 0;
        ArenaAddress source = default;
        ArenaAddress destination = default;
        var slotBytes = 0;
        (BlockKindEnum Kind, ushort Flags, DescriptorKindEnum DescriptorKind) sourceShape = default;

        if (!parts.Coordinator.HoldsPreparedMemory())
        {
            if (!_source.IsNull)
            {
                // A resumed candidate is examined again before using its cursor. The
                // owner edge is still checked by the mover when it finds a vacancy.
                work++;
                candidates++;
                if (!arena.IsRelocationSource(_source, _sizeClass, _owner, _kind))
                {
                    _source = default;
                }
            }

            // Start another sweep only on a new turn. Capture its extent once so
            // continuous growth cannot make the sweep unending.
            if (_source.IsNull && _region == _extent)
            {
                _region = 0;
                _extent = arena.RelocationRegionExtent;
            }

            while (work < SelectionWorkLimit)
            {
                if (!_source.IsNull)
                {
                    if (TryNextVacancy(parts, ref work, out source, out destination, out slotBytes, out sourceShape))
                    {
                        break;
                    }
                }
                else if (_region < _extent)
                {
                    SeekSource(arena, ref work, ref candidates);
                }
                else
                {
                    break;
                }
            }
        }

        // Neither a directed move nor reclamation obtains a segment. A decrease
        // here therefore counts actual native returns, separately from the reserve.
        var returned = segments - arena.Counters.Segments;
        return new MaintenanceTurnSample(true, 0, candidates, work, reclaimed + textWork, source, destination, slotBytes,
            returned, (long)returned * arena.SegmentSize, parts.Retired.RelocationBytes, sourceShape.Kind,
            sourceShape.Flags, sourceShape.DescriptorKind, textWork);
    }

    private void SeekSource(Arena arena, ref int work, ref int candidates)
    {
        work++;
        if (_slot < 0)
        {
            if (arena.RelocationSlotsAt(_region) == 0)
            {
                _region++;
            }
            else
            {
                _slot = 0;
            }

            return;
        }

        var address = arena.RelocationSlotAt(_region, _slot, out var slots, out var sizeClass);
        if (++_slot >= slots)
        {
            _slot = -1;
            _region++;
        }

        if (address.IsNull)
        {
            return;
        }

        candidates++;
        ref readonly var header = ref arena.Header(address);
        if (header.Kind is BlockKindEnum.Root or BlockKindEnum.Value or BlockKindEnum.Chunk
            or BlockKindEnum.ChunkDirectory or BlockKindEnum.Lookup or BlockKindEnum.SharedText
            or BlockKindEnum.SharedTextDirectory or BlockKindEnum.SharedTextChunk)
        {
            _source = address;
            _owner = header.Root;
            _kind = header.Kind;
            _sizeClass = sizeClass;
            _destination = -1;
        }
    }

    private bool TryNextVacancy(DatabaseParts parts, ref int work, out ArenaAddress source,
        out ArenaAddress destination, out int slotBytes,
        out (BlockKindEnum Kind, ushort Flags, DescriptorKindEnum DescriptorKind) sourceShape)
    {
        source = default;
        destination = default;
        slotBytes = 0;
        sourceShape = default;
        var arena = parts.Arena;
        var bytes = SizeClasses.SizeOf(_sizeClass);
        var evacuation = _sizeClass >= SizeClasses.FirstEvacuationClass;
        var limit = evacuation ? _extent : arena.EarlierRelocationExtent(_source);
        if (bytes > Arena.MaxBlockSize - parts.Retired.RelocationBytes || limit == 0 || _destination == limit)
        {
            _source = default;
            return false;
        }

        work++;
        long region;
        if (evacuation)
        {
            region = arena.EvacuationVacancyAt(_destination, _sizeClass, _source.Segment);
        }
        else
        {
            region = _destination < 0
                ? arena.RelocationHead(_sizeClass, _source.Segment)
                : arena.RelocationVacancyAt(_destination, _sizeClass);
        }

        _destination++;
        if (region == 0)
        {
            return false;
        }

        var old = _source;
        _source = default;
        // A shared locator has no descriptor. Only its chunks have an
        // incoming Block descriptor, which the text mover validates.
        var incoming = _kind == BlockKindEnum.SharedTextChunk ? DescriptorKindEnum.Block : default;
        var moved = _kind switch
        {
            BlockKindEnum.Root => RootRelocation.TryMove(parts, _owner, old, region, out destination),
            BlockKindEnum.SharedText or BlockKindEnum.SharedTextDirectory or BlockKindEnum.SharedTextChunk =>
                TextRelocation.TryMove(parts, _owner, old, region, out destination),
            _ => CompoundRelocation.TryMove(parts, _owner, old, region, out destination, out incoming),
        };
        if (moved)
        {
            source = old;
            slotBytes = bytes;
            // The source was just queued for retirement under this same Writes
            // lock. Capture its flags before entering the observer.
            sourceShape = (_kind, arena.Header(old).Flags, incoming);
        }

        // A vacancy admits one owner walk in a turn, even if validation or
        // the retirement queue refuses the move. Resume with the next source.
        return true;
    }
}
