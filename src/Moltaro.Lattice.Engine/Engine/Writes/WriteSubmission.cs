using Moltaro.Lattice.Access;
using Moltaro.Lattice.Access.Updates;
using Moltaro.Lattice.Engine.Entities;

namespace Moltaro.Lattice.Engine.Writes;

// The inputs carried across admission, including the optional wait for a session.
// A batch supplies members and keys in place of the inputs of a single write.
internal readonly record struct WriteSubmission(
    EntityTable? Table = null,
    WriteKindEnum Kind = default,
    EntityKey Key = default,
    object?[]? Values = null,
    LatticeRevision? ExpectedRevision = null,
    BatchMember[]? Members = null,
    BatchEntities? Keys = null,
    ForwardedOrigin? Forwarded = null,
    UpdateInput? Update = null,
    byte[]? KeyWidths = null)
{
    public bool IsDelete => Members is null && Kind == WriteKindEnum.Delete;

    public int CommandCount()
    {
        if (Members is null)
        {
            return Update?.Commands.Length ?? 0;
        }

        var commands = 0;
        foreach (ref readonly var member in Members.AsSpan())
        {
            commands = checked(commands + (member.Update?.Commands.Length ?? 0));
        }

        return commands;
    }
}
