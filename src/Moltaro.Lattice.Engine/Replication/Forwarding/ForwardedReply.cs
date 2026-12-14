using Moltaro.Lattice.Access;

namespace Moltaro.Lattice.Replication.Forwarding;

// What the body of a reply says (ForwardEncoding.ReadReply): the result of a forwarded write, or the
// refusal of the master as the exception the caller of the child is given, equal in its error, message,
// Limit, OperationIndex and CommittedPosition. A unique refusal gains its IndexName
// and AttemptedKey once the child validates and accepts the reply. A status reply carries neither;
// IndexId only with the refusal of a value of a unique index.
internal readonly record struct ForwardedReply(LatticeWriteResult? Result, LatticeException? Refusal, int? IndexId,
    byte[]? Bits = null, bool Replay = false, LatticeOperationStatus? Status = null);
