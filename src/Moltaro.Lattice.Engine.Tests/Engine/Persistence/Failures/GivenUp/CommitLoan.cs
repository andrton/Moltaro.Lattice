using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.GivenUp;

// What the engine has lent to a commit, as the provider holds it, beside a copy of every byte made when the call began.
internal sealed class CommitLoan
{
    private readonly ReadOnlyMemory<byte> _admissionState;
    private readonly ReadOnlyMemory<LatticePersistenceDecision> _decisions;
    private readonly byte[] _admissionStateThen;
    private readonly (LatticePersistenceAdmission Admission, byte[] Fingerprint, byte[] Outcome, byte[]? Effects)[] _decisionsThen;

    public CommitLoan(ControlledProvider provider)
    {
        (_admissionState, _decisions) = provider.Lent;
        _admissionStateThen = _admissionState.ToArray();
        _decisionsThen = [.. _decisions.ToArray().Select(decision =>
            (decision.Admission, decision.Admission.Fingerprint.ToArray(), decision.Outcome.ToArray(), decision.Effects?.ToArray()))];
    }

    // The bytes of the journal entries.
    public long EffectsLength => _decisionsThen.Sum(decision => decision.Effects?.LongLength ?? 0);

    public void ExpectIntact(string when)
    {
        Assert.True(_admissionState.Span.SequenceEqual(_admissionStateThen), $"The admission state lent to the commit changed {when}.");
        Assert.Equal(_decisionsThen.Length, _decisions.Length);
        for (var place = 0; place < _decisionsThen.Length; place++)
        {
            var now = _decisions.Span[place];
            var (admission, fingerprint, outcome, effects) = _decisionsThen[place];
            Assert.True(now.Admission.OperationId == admission.OperationId && now.Admission.AdmittedAt == admission.AdmittedAt &&
                now.Admission.ExpiresAt == admission.ExpiresAt, $"The admission of write {place} lent to the commit changed {when}.");
            Assert.True(now.Admission.Fingerprint.Span.SequenceEqual(fingerprint), $"The fingerprint of write {place} lent to the commit changed {when}.");
            Assert.True(now.Outcome.Span.SequenceEqual(outcome), $"The outcome of write {place} lent to the commit changed {when}.");
            Assert.True((now.Effects?.ToArray() ?? []).AsSpan().SequenceEqual(effects ?? []), $"The effects of write {place} lent to the commit changed {when}.");
        }
    }

    // The arrays behind the loan of the provider, without holding them. Not inlined, so that no frame of the test keeps one.
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static WeakReference[] ArraysOf(ControlledProvider provider)
    {
        var (state, decisions) = provider.Lent;
        List<WeakReference> arrays = [new(ArrayOf(state)), new(ArrayOf(decisions))];
        foreach (var decision in decisions.Span)
        {
            arrays.Add(new(ArrayOf(decision.Outcome)));
            if (decision.Effects is { } effects)
            {
                foreach (var piece in effects)
                {
                    arrays.Add(new(ArrayOf(piece)));
                }
            }
        }

        provider.Lent = default;
        return [.. arrays];
    }

    private static T[] ArrayOf<T>(ReadOnlyMemory<T> memory)
    {
        Assert.True(MemoryMarshal.TryGetArray(memory, out var segment), "What was lent is not an array.");
        return segment.Array!;
    }
}
